using System.Numerics;

namespace Limiter.Core;

/// <summary>One atomic decision word per resident identity. All durations use monotonic time.</summary>
public sealed class RateLimiter : IRateLimiter
{
    private const long AnchorMask = (1L << 48) - 1;
    private readonly MonotonicClock _clock;
    private readonly KeyShard[] _shards;
    private readonly int _shardBits;
    private readonly RateAlgorithm _algorithm;
    private readonly int _capacity;
    private readonly long _period;
    private readonly long _idleTicks;
    private readonly long _scale;
    private readonly long _cost;

    /// <summary>Creates an empty per-key limiter using the supplied clock or the system clock.</summary>
    public RateLimiter(RateLimitOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _clock = new(timeProvider ?? TimeProvider.System);
        _algorithm = options.Algorithm;
        _capacity = options.Capacity;
        _period = options.Period.Ticks;
        _idleTicks = options.IdleTimeout.Ticks;

        // Represent period/limit exactly, even for e.g. three requests per second.
        long divisor = Gcd(_period, options.Limit);
        _scale = options.Limit / divisor;
        _cost = _period / divisor;
        if (_algorithm == RateAlgorithm.TokenBucket &&
            options.IdleTimeout.Ticks > (AnchorMask - _cost) / _scale)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                "Use a shorter idle timeout for this fractional token rate (48-bit refill clock).");
        }

        _shardBits = BitOperations.Log2((uint)options.ShardCount);
        _shards = new KeyShard[options.ShardCount];
        for (int i = 0; i < _shards.Length; i++)
            _shards[i] = new(options.MaxKeysPerShard, _idleTicks);
    }

    /// <summary>Slots in use, including idle entries awaiting lazy reclamation.</summary>
    public int ResidentKeys
    {
        get
        {
            int total = 0;
            foreach (var shard in _shards) total += shard.Count;
            return total;
        }
    }

    /// <summary>Snapshot excluding idle keys. This scans the table and is intended for telemetry.</summary>
    public int ActiveKeys
    {
        get
        {
            int total = 0;
            long now = _clock.Ticks;
            foreach (var shard in _shards) total += shard.CountActive(now);
            return total;
        }
    }

    /// <inheritdoc/>
    public RateLimitDecision TryAcquire(ClientKey key)
    {
        uint hash = (uint)key.GetHashCode();
        KeyShard shard = _shards[hash & (uint)(_shards.Length - 1)];
        return shard.Acquire(key, hash >> _shardBits, this);
    }

    // Read state before sampling the clock so now never predates the observed refill anchor.
    // Re-check expiration whenever a contended retry re-samples the clock.
    internal bool TryDecide(ref KeySlot slot, out RateLimitDecision decision)
    {
        long old = Volatile.Read(ref slot.State);
        long now = _clock.Ticks;
        while (now - Volatile.Read(ref slot.LastSeen) < _idleTicks)
        {
            long next;
            decision = _algorithm switch
            {
                RateAlgorithm.Gcra => Gcra(old, now, out next),
                RateAlgorithm.TokenBucket => TokenBucket(old, now, out next),
                _ => SlidingWindow(old, now, out next)
            };
            long observed = decision.IsAllowed
                ? Interlocked.CompareExchange(ref slot.State, next, old)
                : Volatile.Read(ref slot.State);
            if (observed == old)
            {
                slot.Touch(now);
                return true;
            }

            old = observed;
            now = _clock.Ticks;
        }

        decision = default;
        return false;
    }

    internal long Now => _clock.Ticks;

    internal long InitialState(long now) => _algorithm switch
    {
        RateAlgorithm.Gcra => unchecked(now * _scale),
        RateAlgorithm.TokenBucket => PackTokens(unchecked(now * _scale), _capacity),
        _ => 0
    };

    // The TAT is an absolute scaled timestamp. Only its distance from now matters.
    private RateLimitDecision Gcra(long tat, long now, out long next)
    {
        long time = unchecked(now * _scale);
        long debt = Math.Max(0, unchecked(tat - time));
        long tolerance = (_capacity - 1) * _cost;
        long excess = debt - tolerance;
        next = unchecked(time + debt + _cost);
        if (excess > 0)
            return new(false, _capacity, 0, CreditMs(excess), CreditMs(debt));

        int remaining = (int)((tolerance - debt) / _cost);
        return new(true, _capacity, remaining, 0, CreditMs(debt + _cost));
    }

    // High 48 bits hold the last whole-token boundary. The low 16 hold whole tokens.
    // Carry the fractional remainder forward, discarding excess credit only at saturation.
    private RateLimitDecision TokenBucket(long state, long now, out long next)
    {
        long time = unchecked(now * _scale);
        long elapsed = (time - (state >>> 16)) & AnchorMask;
        long earned = Math.DivRem(elapsed, _cost, out long fraction);
        long available = (ushort)state + earned;
        if (available >= _capacity)
        {
            available = _capacity;
            fraction = 0;
        }

        int remaining = (int)available - 1;
        if (remaining < 0)
        {
            next = state;
            return new(false, _capacity, 0, CreditMs(_cost - fraction),
                CreditMs(_capacity * _cost - fraction));
        }

        next = PackTokens(time - fraction, remaining);
        return new(true, _capacity, remaining, 0, CreditMs((_capacity - remaining) * _cost - fraction));
    }

    private static long PackTokens(long anchor, int whole) => (anchor << 16) | (ushort)whole;

    // [window number mod 2^32 | previous count : 16 | current count : 16].
    // Keep the weighted sum in period-ticks, so rounding cannot admit an extra call.
    private RateLimitDecision SlidingWindow(long state, long now, out long next)
    {
        uint window = (uint)Math.DivRem(now, _period, out long age);
        uint delta = unchecked(window - (uint)(state >>> 32));
        int current = delta == 0 ? (ushort)state : 0;
        int previous = delta switch { 0 => (ushort)(state >> 16), 1 => (ushort)state, _ => 0 };
        long untilBoundary = _period - age;
        long headroom = (_capacity - current) * _period - previous * untilBoundary;
        if (headroom < _period)
        {
            // A full current window must roll over before any of its weight can decay.
            long wait = current == _capacity
                ? untilBoundary + Ceiling(_period, current)
                : Ceiling(_period - headroom, previous);
            next = state;
            return new(false, _capacity, 0, ToMs(wait), ToMs(untilBoundary + (current > 0 ? _period : 0)));
        }

        next = ((long)window << 32) | ((long)previous << 16) | (uint)(current + 1);
        return new(true, _capacity, (int)(headroom / _period) - 1, 0, ToMs(untilBoundary + _period));
    }

    private long CreditMs(long credits) => Ceiling(credits, _scale * TimeSpan.TicksPerMillisecond);
    private static long ToMs(long ticks) => Ceiling(ticks, TimeSpan.TicksPerMillisecond);
    private static long Ceiling(long value, long unit) => (value + unit - 1) / unit;

    private static long Gcd(long a, long b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }
}
