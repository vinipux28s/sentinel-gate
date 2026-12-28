using Limiter.Core;

namespace Limiter.Proxy;

public readonly record struct Admission(RateLimitDecision Decision, CircuitPermit Permit, int RejectionStatus, bool CircuitOpen = false)
{
    public bool Admitted => RejectionStatus == 0;
}

public readonly record struct Telemetry(
    long Allowed, long Dropped, long CircuitOpen, long Failed, long InternalErrors, long StreamErrors,
    double P50, double P95, double P99, string CircuitState, int ActiveKeys);

/// <summary>One policy shared by all requests to an upstream, or by one isolated demo session.</summary>
public sealed class TrafficGate
{
    private readonly IRateLimiter _limiter;
    private readonly ICircuitBreaker _breaker;
    private readonly int _capacity;
    private readonly bool _failOpen;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly long _clockOrigin;
    private readonly long _snapshotTtlTicks;
    private readonly Lock _snapshotLock = new();
    private readonly long[] _latencies = CreateLatencies();
    private CachedSnapshot? _cachedSnapshot;
    private long _allowed, _dropped, _circuitOpen, _failed, _internalErrors, _streamErrors, _samples;

    private sealed class CachedSnapshot(Telemetry telemetry, long timestampTicks)
    {
        public readonly Telemetry Telemetry = telemetry;
        public readonly long TimestampTicks = timestampTicks;
    }

    public TrafficGate(IRateLimiter limiter, ICircuitBreaker breaker, int capacity, bool failOpen, ILogger logger)
        : this(limiter, breaker, capacity, failOpen, logger, TimeProvider.System, TimeSpan.Zero) { }

    public TrafficGate(
        IRateLimiter limiter,
        ICircuitBreaker breaker,
        int capacity,
        bool failOpen,
        ILogger logger,
        TimeProvider? clock,
        TimeSpan snapshotCacheTtl)
    {
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(breaker);
        ArgumentNullException.ThrowIfNull(logger);
        if (snapshotCacheTtl < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(snapshotCacheTtl));
        _limiter = limiter;
        _breaker = breaker;
        _capacity = capacity;
        _failOpen = failOpen;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _clockOrigin = _clock.GetTimestamp();
        _snapshotTtlTicks = snapshotCacheTtl.Ticks;
    }

    private static long[] CreateLatencies()
    {
        var latencies = new long[512];
        Array.Fill(latencies, -1L);
        return latencies;
    }

    public static TrafficGate Create(ProxySettings settings, TimeProvider clock, ILogger logger) =>
        new(new RateLimiter(settings.Rate, clock), new CircuitBreaker(settings.Circuit, clock),
            settings.Rate.Capacity, settings.FailOpen, logger, clock, settings.MetricsCacheDuration);

    public Admission Enter(ClientKey key)
    {
        var decision = new RateLimitDecision(true, _capacity, 0, 0, 0);
        CircuitPermit permit = default;
        try
        {
            decision = _limiter.TryAcquire(key);
            if (!decision.IsAllowed)
            {
                Interlocked.Increment(ref _dropped);
                return new(decision, default, StatusCodes.Status429TooManyRequests);
            }
            if (!_breaker.TryEnter(out permit))
            {
                Interlocked.Increment(ref _circuitOpen);
                return new(decision, default, StatusCodes.Status503ServiceUnavailable, CircuitOpen: true);
            }
        }
        catch (Exception ex)
        {
            InternalFault(ex);
            if (!_failOpen) return new(decision, default, StatusCodes.Status503ServiceUnavailable);
        }
        Interlocked.Increment(ref _allowed);
        return new(decision, permit, 0);
    }

    public void Complete(Admission admission, bool failed, TimeSpan? ttfb)
    {
        if (failed) Interlocked.Increment(ref _failed);
        if (ttfb is { } elapsed)
        {
            long ticks = Math.Max(0L, elapsed.Ticks);
            long i = Interlocked.Increment(ref _samples) - 1;
            Volatile.Write(ref _latencies[i & (_latencies.Length - 1)], ticks);
        }
        try
        {
            // Even when timing is unavailable the upstream status is authoritative.
            _breaker.Complete(admission.Permit, failed, ttfb.GetValueOrDefault());
        }
        catch (Exception ex)
        {
            // A failed trip can leave the only half-open probe reserved forever.
            Abandon(admission);
            InternalFault(ex);
        }
    }

    public void Abandon(Admission admission)
    {
        try { _breaker.Abandon(admission.Permit); }
        catch (Exception ex) { InternalFault(ex); }
    }

    internal void StreamError() => Interlocked.Increment(ref _streamErrors);

    internal void InternalFault(Exception error)
    {
        Interlocked.Increment(ref _internalErrors);
        _logger.LogError(error, "Internal traffic policy failure (FailOpen={FailOpen})", _failOpen);
    }

    public Telemetry Snapshot()
    {
        if (_snapshotTtlTicks <= 0)
            return ComputeSnapshot();

        CachedSnapshot? cached = Volatile.Read(ref _cachedSnapshot);
        long now = MonotonicTicks();
        if (cached is not null && now >= cached.TimestampTicks && now - cached.TimestampTicks < _snapshotTtlTicks)
            return cached.Telemetry;

        lock (_snapshotLock)
        {
            now = MonotonicTicks();
            cached = _cachedSnapshot;
            if (cached is not null && now >= cached.TimestampTicks && now - cached.TimestampTicks < _snapshotTtlTicks)
                return cached.Telemetry;

            Telemetry telemetry = ComputeSnapshot();
            long completedAt = MonotonicTicks();
            Volatile.Write(ref _cachedSnapshot, new CachedSnapshot(telemetry, completedAt));
            return telemetry;
        }
    }

    private long MonotonicTicks() => Math.Max(0L, _clock.GetElapsedTime(_clockOrigin).Ticks);

    private Telemetry ComputeSnapshot()
    {
        int bound = (int)Math.Min(_latencies.Length, Volatile.Read(ref _samples));
        Span<long> buffer = stackalloc long[512];
        int n = 0;
        for (int i = 0; i < bound; i++)
        {
            long ticks = Volatile.Read(ref _latencies[i]);
            if (ticks >= 0) buffer[n++] = ticks;
        }
        Span<long> sample = buffer[..n];
        sample.Sort();
        return new(Volatile.Read(ref _allowed), Volatile.Read(ref _dropped),
            Volatile.Read(ref _circuitOpen), Volatile.Read(ref _failed), Volatile.Read(ref _internalErrors),
            Volatile.Read(ref _streamErrors), Percentile(sample, 50), Percentile(sample, 95),
            Percentile(sample, 99), _breaker.State.ToString(), _limiter is RateLimiter rate ? rate.ActiveKeys : 0);
    }

    private static double Percentile(ReadOnlySpan<long> sorted, int percentile) =>
        sorted.IsEmpty ? 0 : sorted[(sorted.Length * percentile + 99) / 100 - 1] / (double)TimeSpan.TicksPerMillisecond;
}
