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
    /// <summary>Current phase. An expired open circuit enters recovery on the next admission attempt.</summary>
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
    private const ulong PayloadMask = (1UL << EpochShift) - 1;
    private const ulong EpochMask = 0xffffUL << EpochShift;
    private const ulong Open = (ulong)CircuitState.Open << ModeShift;
    private const ulong HalfOpen = (ulong)CircuitState.HalfOpen << ModeShift;

    private readonly CircuitOptions _options;
    private readonly MonotonicClock _clock;
    private readonly ulong _probes;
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
    }

    /// <inheritdoc/>
    public CircuitState State => Mode(Volatile.Read(ref _word));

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

            ulong probe, next;
            switch (Mode(word))
            {
                case CircuitState.Closed:
                    permit = new(generation, 0);
                    return true;
                case CircuitState.Open:
                    if ((ulong)_clock.Ticks < (word & PayloadMask) * TimeSpan.TicksPerMillisecond)
                        return false;
                    probe = 1;
                    next = HalfOpen | epoch | probe;
                    break;
                default:
                    ulong free = _probes & ~word;
                    if (free == 0) return false;
                    probe = free & unchecked(0UL - free);
                    next = word | probe;
                    break;
            }
            if (Volatile.Read(ref _generation) != generation) continue;
            if (Interlocked.CompareExchange(ref _word, next, word) == word)
            {
                permit = new(generation, probe);
                return true;
            }
        }
    }

    /// <inheritdoc/>
    public void Complete(CircuitPermit permit, bool failed, TimeSpan timeToFirstByte) =>
        Record(permit, failed, timeToFirstByte >= _options.SlowThreshold, false);

    // Client cancellation is not upstream failure. Return its probation slot, if any.
    /// <inheritdoc/>
    public void Abandon(CircuitPermit permit)
    {
        if (permit.Probe != 0) Record(permit, false, false, true);
    }

    private void Record(CircuitPermit permit, bool failed, bool slow, bool abandoned)
    {
        if (!permit.Granted) return;
        ulong word = Volatile.Read(ref _word);
        while (true)
        {
            if ((word & EpochMask) != Tag(permit.Generation) ||
                Volatile.Read(ref _generation) != permit.Generation) return;
            ulong next;
            if (permit.Probe == 0)
            {
                if (Mode(word) != CircuitState.Closed) return;
                next = Append(word, failed, slow);
            }
            else
            {
                if (Mode(word) != CircuitState.HalfOpen || (word & permit.Probe) == 0) return;
                ulong success = permit.Probe << PlaneWidth;
                if ((word & success) != 0) return;
                if (abandoned) next = word & ~permit.Probe;
                else if (failed || slow) next = Trip(word);
                else
                {
                    next = word | success;
                    if (((next >> PlaneWidth) & _probes) == _probes)
                        next = word & EpochMask; // closed, with an empty ring
                }
            }
            // Trip reads the provider, which may have yielded while the circuit cycled.
            if (Mode(next) == CircuitState.Open && Volatile.Read(ref _generation) != permit.Generation) return;
            ulong observed = Interlocked.CompareExchange(ref _word, next, word);
            if (observed == word) return;
            word = observed;
        }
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
            return Trip(word);

        return (word & EpochMask) | ((ulong)nextCursor << (2 * PlaneWidth)) | (slows << PlaneWidth) | errors;
    }

    private ulong Trip(ulong word)
    {
        ulong epoch = ((word & EpochMask) + (1UL << EpochShift)) & EpochMask;
        ulong deadline = (ulong)_clock.Ticks + (ulong)_options.OpenDuration.Ticks;
        ulong deadlineMs = Math.Min(PayloadMask,
            (deadline + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
        return Open | epoch | deadlineMs;
    }

    private static ulong Tag(ulong generation) => (generation << EpochShift) & EpochMask;
    private static CircuitState Mode(ulong word) => (CircuitState)(word >> ModeShift);
}
