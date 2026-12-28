using System.Numerics;

namespace Limiter.Core;

/// <summary>Admission phase of a circuit breaker.</summary>
public enum CircuitState
{
    /// <summary>Admit calls and track outcomes.</summary>
    Closed,
    /// <summary>Reject calls until the recovery delay expires.</summary>
    Open,
    /// <summary>Allow only a bounded set of recovery probes.</summary>
    HalfOpen
}

/// <summary>Configures trip thresholds and recovery probes.</summary>
public sealed record CircuitOptions
{
    /// <summary>Number of recent completed calls to retain, from 1 through 20.</summary>
    public int WindowSize { get; init; } = 20;
    /// <summary>Minimum recorded calls before evaluating thresholds, from one through the window size.</summary>
    public int MinimumCalls { get; init; } = 10;
    /// <summary>Failure percentage at or above which the circuit opens (1–100).</summary>
    public int ErrorPercent { get; init; } = 50;
    /// <summary>Slow-call percentage at or above which the circuit opens (1–100).</summary>
    public int SlowPercent { get; init; } = 50;
    /// <summary>Calls taking at least this long to return the first byte count as slow.</summary>
    public TimeSpan SlowThreshold { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Delay before the next recovery attempt, from one millisecond through one day.</summary>
    public TimeSpan OpenDuration { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Successful, fast probes required to close the circuit, from 1 through 20.</summary>
    public int ProbeCount { get; init; } = 1;
    /// <summary>
    /// Maximum duration a half-open probe reservation stays active before expiring, from one millisecond
    /// through one day, or <see cref="Timeout.InfiniteTimeSpan"/> to disable expiration. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        if (WindowSize is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(WindowSize));
        if (MinimumCalls < 1 || MinimumCalls > WindowSize) throw new ArgumentOutOfRangeException(nameof(MinimumCalls));
        if (ErrorPercent is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(ErrorPercent));
        if (SlowPercent is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(SlowPercent));
        if (SlowThreshold <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(SlowThreshold));
        if (OpenDuration < TimeSpan.FromMilliseconds(1) || OpenDuration > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(OpenDuration));
        if (ProbeCount is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(ProbeCount));
        if (ProbeTimeout != Timeout.InfiniteTimeSpan &&
            (ProbeTimeout < TimeSpan.FromMilliseconds(1) || ProbeTimeout > TimeSpan.FromDays(1)))
            throw new ArgumentOutOfRangeException(nameof(ProbeTimeout));
    }
}

/// <summary>Complete or abandon each granted permit exactly once on its issuing breaker.</summary>
public readonly struct CircuitPermit
{
    internal CircuitPermit(ulong generation, ulong probe) => (Generation, Probe, Granted) = (generation, probe, true);
    internal ulong Generation { get; }
    internal ulong Probe { get; }
    internal bool Granted { get; }
}

/// <summary>Gates calls to a shared resource based on recent failures and latency.</summary>
public interface ICircuitBreaker
{
    /// <summary>Current effective phase. Reports <see cref="CircuitState.HalfOpen"/> once an open circuit's recovery delay has elapsed.</summary>
    CircuitState State { get; }
    /// <summary>Returns true and issues a permit if a call may proceed. Complete or abandon each issued permit once.</summary>
    bool TryEnter(out CircuitPermit permit);
    /// <summary>Records whether the permitted call failed and how long it took to receive the first byte.</summary>
    void Complete(CircuitPermit permit, bool failed, TimeSpan timeToFirstByte);
    /// <summary>Discards a permit without recording an outcome and frees any reserved probe slot.</summary>
    void Abandon(CircuitPermit permit);
}

/// <summary>
/// A single CAS word publishes history, phase and permits together. Two 20-bit bitmaps
/// form a ring of (error, slow) outcomes. No torn sample can trigger a transition.
/// </summary>
public sealed class CircuitBreaker : ICircuitBreaker
{
    // [state:2 | epoch:16 | payload:46]. Closed payload is [cursor:6 | slow:20 | error:20].
    // Open stores the deadline in monotonic milliseconds. HalfOpen stores issued/success masks.
    private const int ModeShift = 62;
    private const int EpochShift = 46;
    private const int PlaneWidth = 20;
    private const ulong PlaneMask = (1UL << PlaneWidth) - 1;
    private const ulong LeaseMask = (1UL << (64 - PlaneWidth)) - 1;
    private const ulong PayloadMask = (1UL << EpochShift) - 1;
    private const ulong EpochMask = 0xffffUL << EpochShift;
    private const ulong Open = (ulong)CircuitState.Open << ModeShift;
    private const ulong HalfOpen = (ulong)CircuitState.HalfOpen << ModeShift;

    private readonly CircuitOptions _options;
    private readonly MonotonicClock _clock;
    private readonly ulong _probes;
    private readonly long _probeTimeoutTicks;
    private readonly Lock _recovery = new();
    private readonly long[] _probeDeadlines;
    private readonly ulong[] _probeLeases;
    private ulong _nextLease;
    private long _earliestProbeDeadline = long.MaxValue;
    private ulong _word;
    // The packed epoch is a tag, not a permit identity. A full generation distinguishes
    // old requests from the new group when the tag rolls over after 65,536 trips.
    private ulong _generation;

    /// <summary>Creates a closed circuit using the supplied clock or the system clock.</summary>
    public CircuitBreaker(CircuitOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _clock = new(timeProvider ?? TimeProvider.System);
        _probes = (1UL << options.ProbeCount) - 1;
        _probeTimeoutTicks = options.ProbeTimeout == Timeout.InfiniteTimeSpan ? 0 : options.ProbeTimeout.Ticks;
        _probeDeadlines = new long[options.ProbeCount];
        Array.Fill(_probeDeadlines, long.MaxValue);
        _probeLeases = new ulong[options.ProbeCount];
    }

    /// <inheritdoc/>
    public CircuitState State
    {
        get
        {
            ulong word = Volatile.Read(ref _word);
            CircuitState state = Mode(word);
            if (state == CircuitState.Open &&
                (ulong)_clock.Ticks >= (word & PayloadMask) * TimeSpan.TicksPerMillisecond)
                return CircuitState.HalfOpen;
            return state;
        }
    }

    /// <inheritdoc/>
    public bool TryEnter(out CircuitPermit permit)
    {
        permit = default;
        while (true)
        {
            ulong generation = Volatile.Read(ref _generation);
            ulong word = Volatile.Read(ref _word);
            ulong epoch = word & EpochMask;
            if (Tag(generation) != epoch)
            {
                // Trip publishes Open with the next tag. Any arriving thread can
                // finish the generation change before the first probe is issued.
                if (Mode(word) == CircuitState.Open && Tag(generation + 1) == epoch)
                    Interlocked.CompareExchange(ref _generation, generation + 1, generation);
                continue;
            }

            switch (Mode(word))
            {
                case CircuitState.Closed:
                    permit = new(generation, 0);
                    return true;
                case CircuitState.Open:
                    if ((ulong)_clock.Ticks < (word & PayloadMask) * TimeSpan.TicksPerMillisecond)
                        return false;
                    if (TryEnterRecovery(out permit, out bool retryFromOpen))
                        return true;
                    if (!retryFromOpen) return false;
                    continue;
                default:
                    ulong free = _probes & ~word;
                    if (free == 0)
                    {
                        if (_probeTimeoutTicks == 0) return false;
                        long earliest = Volatile.Read(ref _earliestProbeDeadline);
                        if (earliest == long.MaxValue)
                        {
                            if (Volatile.Read(ref _word) != word) continue;
                            return false;
                        }
                        if (_clock.Ticks < earliest) return false;
                    }
                    if (TryEnterRecovery(out permit, out bool retryFromHalfOpen))
                        return true;
                    if (!retryFromHalfOpen) return false;
                    continue;
            }
        }
    }

    /// <inheritdoc/>
    public void Complete(CircuitPermit permit, bool failed, TimeSpan timeToFirstByte)
    {
        if (!permit.Granted) return;
        bool slow = timeToFirstByte >= _options.SlowThreshold;
        if (permit.Probe == 0) RecordClosed(permit, failed, slow);
        else RecordRecovery(permit, failed, slow, abandoned: false);
    }

    // Client cancellation is not upstream failure. Return its probation slot, if any.
    /// <inheritdoc/>
    public void Abandon(CircuitPermit permit)
    {
        if (permit.Granted && permit.Probe != 0)
            RecordRecovery(permit, failed: false, slow: false, abandoned: true);
    }

    private ulong SynchronizeGeneration(out ulong word)
    {
        while (true)
        {
            ulong generation = Volatile.Read(ref _generation);
            word = Volatile.Read(ref _word);
            ulong epoch = word & EpochMask;
            if (Tag(generation) == epoch) return generation;
            if (Mode(word) == CircuitState.Open && Tag(generation + 1) == epoch)
                Interlocked.CompareExchange(ref _generation, generation + 1, generation);
        }
    }

    private bool TryEnterRecovery(out CircuitPermit permit, out bool retry)
    {
        permit = default;
        retry = false;
        lock (_recovery)
        {
            ulong generation = SynchronizeGeneration(out ulong word);
            ulong epoch = word & EpochMask;
            CircuitState mode = Mode(word);
            if (mode == CircuitState.Closed)
            {
                permit = new(generation, 0);
                return true;
            }

            long now = _clock.Ticks;
            if (mode == CircuitState.Open)
            {
                if ((ulong)now < (word & PayloadMask) * TimeSpan.TicksPerMillisecond)
                    return false;

                Array.Fill(_probeDeadlines, long.MaxValue);
                Array.Clear(_probeLeases);
                ulong lease = NextLease();
                long deadline = ProbeDeadline(now);
                _probeDeadlines[0] = deadline;
                _probeLeases[0] = lease;
                // Publish the tighter deadline before exposing HalfOpen so lock-free readers cannot miss expiry.
                Volatile.Write(ref _earliestProbeDeadline, deadline);
                ulong next = HalfOpen | epoch | 1UL;
                if (Interlocked.CompareExchange(ref _word, next, word) == word)
                {
                    permit = new(generation, 1UL | (lease << PlaneWidth));
                    return true;
                }
                retry = true;
                return false;
            }

            ulong free = _probes & ~word;
            if (free != 0)
            {
                ulong probeBit = free & unchecked(0UL - free);
                int slot = BitOperations.TrailingZeroCount(probeBit);
                ulong lease = NextLease();
                long deadline = ProbeDeadline(now);
                _probeDeadlines[slot] = deadline;
                _probeLeases[slot] = lease;
                ulong next = word | probeBit;
                UpdateEarliestDeadline(next);
                if (Interlocked.CompareExchange(ref _word, next, word) == word)
                {
                    permit = new(generation, probeBit | (lease << PlaneWidth));
                    return true;
                }
                retry = true;
                return false;
            }

            if (_probeTimeoutTicks == 0) return false;

            ulong pending = (word & _probes) & ~((word >> PlaneWidth) & _probes);
            while (pending != 0)
            {
                ulong probeBit = pending & unchecked(0UL - pending);
                pending ^= probeBit;
                int slot = BitOperations.TrailingZeroCount(probeBit);
                long slotDeadline = _probeDeadlines[slot];
                if (slotDeadline != long.MaxValue && now >= slotDeadline)
                {
                    ulong lease = NextLease();
                    long deadline = ProbeDeadline(now);
                    _probeDeadlines[slot] = deadline;
                    _probeLeases[slot] = lease;
                    UpdateEarliestDeadline(word);
                    permit = new(generation, probeBit | (lease << PlaneWidth));
                    return true;
                }
            }
            return false;
        }
    }

    private void RecordClosed(CircuitPermit permit, bool failed, bool slow)
    {
        ulong word = Volatile.Read(ref _word);
        while (true)
        {
            if ((word & EpochMask) != Tag(permit.Generation) ||
                Volatile.Read(ref _generation) != permit.Generation ||
                Mode(word) != CircuitState.Closed) return;
            ulong next = Append(word, failed, slow);
            // Trip reads the provider, which may have yielded while the circuit cycled.
            if (Mode(next) == CircuitState.Open && Volatile.Read(ref _generation) != permit.Generation) return;
            ulong observed = Interlocked.CompareExchange(ref _word, next, word);
            if (observed == word) return;
            word = observed;
        }
    }

    private void RecordRecovery(CircuitPermit permit, bool failed, bool slow, bool abandoned)
    {
        lock (_recovery)
        {
            ulong generation = SynchronizeGeneration(out ulong word);
            if (generation != permit.Generation || Mode(word) != CircuitState.HalfOpen) return;

            ulong probeBit = permit.Probe & PlaneMask;
            ulong lease = permit.Probe >> PlaneWidth;
            if (probeBit == 0 || (word & probeBit) == 0) return;

            ulong successBit = probeBit << PlaneWidth;
            if ((word & successBit) != 0) return;

            int slot = BitOperations.TrailingZeroCount(probeBit);
            if (slot >= _probeLeases.Length || _probeLeases[slot] != lease) return;

            long now = 0;
            if (!abandoned && (_probeTimeoutTicks != 0 || failed || slow))
                now = _clock.Ticks;

            if (!abandoned && _probeTimeoutTicks != 0)
            {
                long slotDeadline = _probeDeadlines[slot];
                if (slotDeadline != long.MaxValue && now >= slotDeadline)
                {
                    _probeDeadlines[slot] = long.MaxValue;
                    _probeLeases[slot] = 0;
                    ulong released = word & ~probeBit;
                    Interlocked.CompareExchange(ref _word, released, word);
                    UpdateEarliestDeadline(released);
                    return;
                }
            }

            if (abandoned)
            {
                _probeDeadlines[slot] = long.MaxValue;
                _probeLeases[slot] = 0;
                ulong released = word & ~probeBit;
                Interlocked.CompareExchange(ref _word, released, word);
                UpdateEarliestDeadline(released);
                return;
            }

            if (failed || slow)
            {
                ulong reopened = Trip(word, now);
                Interlocked.CompareExchange(ref _word, reopened, word);
                Array.Fill(_probeDeadlines, long.MaxValue);
                Array.Clear(_probeLeases);
                Volatile.Write(ref _earliestProbeDeadline, long.MaxValue);
                return;
            }

            _probeDeadlines[slot] = long.MaxValue;
            _probeLeases[slot] = 0;
            ulong next = word | successBit;
            if (((next >> PlaneWidth) & _probes) == _probes)
            {
                ulong closed = word & EpochMask;
                Interlocked.CompareExchange(ref _word, closed, word);
                Array.Fill(_probeDeadlines, long.MaxValue);
                Array.Clear(_probeLeases);
                Volatile.Write(ref _earliestProbeDeadline, long.MaxValue);
            }
            else
            {
                Interlocked.CompareExchange(ref _word, next, word);
                UpdateEarliestDeadline(next);
            }
        }
    }

    private ulong NextLease()
    {
        ulong lease = (_nextLease + 1) & LeaseMask;
        if (lease == 0) lease = 1;
        _nextLease = lease;
        return lease;
    }

    private long ProbeDeadline(long now) =>
        _probeTimeoutTicks == 0 || now >= long.MaxValue - _probeTimeoutTicks
            ? long.MaxValue
            : now + _probeTimeoutTicks;

    private void UpdateEarliestDeadline(ulong halfOpenWord)
    {
        ulong pending = (halfOpenWord & _probes) & ~((halfOpenWord >> PlaneWidth) & _probes);
        long earliest = long.MaxValue;
        while (pending != 0)
        {
            ulong bit = pending & unchecked(0UL - pending);
            pending ^= bit;
            int slot = BitOperations.TrailingZeroCount(bit);
            long deadline = _probeDeadlines[slot];
            if (deadline < earliest) earliest = deadline;
        }
        Volatile.Write(ref _earliestProbeDeadline, earliest);
    }

    private ulong Append(ulong word, bool failed, bool slow)
    {
        int size = _options.WindowSize;
        // Cursor 0..size-1 is the initial fill. Once full use size..2*size-1.
        int cursor = (int)((word & PayloadMask) >> (2 * PlaneWidth));
        int position = cursor >= size ? cursor - size : cursor;
        int count = Math.Min(cursor + 1, size);
        int nextCursor = cursor + 1 == 2 * size ? size : cursor + 1;
        ulong bit = 1UL << position;
        ulong errors = ((word & PlaneMask) & ~bit) | (failed ? bit : 0);
        ulong slows = (((word >> PlaneWidth) & PlaneMask) & ~bit) | (slow ? bit : 0);
        if (count >= _options.MinimumCalls &&
            (100 * BitOperations.PopCount(errors) >= count * _options.ErrorPercent ||
             100 * BitOperations.PopCount(slows) >= count * _options.SlowPercent))
            return Trip(word, _clock.Ticks);

        return (word & EpochMask) | ((ulong)nextCursor << (2 * PlaneWidth)) | (slows << PlaneWidth) | errors;
    }

    private ulong Trip(ulong word, long now)
    {
        ulong epoch = ((word & EpochMask) + (1UL << EpochShift)) & EpochMask;
        ulong deadline = (ulong)now + (ulong)_options.OpenDuration.Ticks;
        ulong deadlineMs = Math.Min(PayloadMask,
            (deadline + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
        return Open | epoch | deadlineMs;
    }

    private static ulong Tag(ulong generation) => (generation << EpochShift) & EpochMask;
    private static CircuitState Mode(ulong word) => (CircuitState)(word >> ModeShift);
}
