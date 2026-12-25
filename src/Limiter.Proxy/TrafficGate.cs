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
public sealed class TrafficGate(
    IRateLimiter limiter, ICircuitBreaker breaker, int capacity, bool failOpen, ILogger logger)
{
    private readonly long[] _latencies = CreateLatencies();
    private long _allowed, _dropped, _circuitOpen, _failed, _internalErrors, _streamErrors, _samples;

    private static long[] CreateLatencies()
    {
        var latencies = new long[512];
        Array.Fill(latencies, -1L);
        return latencies;
    }

    public static TrafficGate Create(ProxySettings settings, TimeProvider clock, ILogger logger) =>
        new(new RateLimiter(settings.Rate, clock), new CircuitBreaker(settings.Circuit, clock),
            settings.Rate.Capacity, settings.FailOpen, logger);

    public Admission Enter(ClientKey key)
    {
        var decision = new RateLimitDecision(true, capacity, 0, 0, 0);
        CircuitPermit permit = default;
        try
        {
            decision = limiter.TryAcquire(key);
            if (!decision.IsAllowed)
            {
                Interlocked.Increment(ref _dropped);
                return new(decision, default, StatusCodes.Status429TooManyRequests);
            }
            if (!breaker.TryEnter(out permit))
            {
                Interlocked.Increment(ref _circuitOpen);
                return new(decision, default, StatusCodes.Status503ServiceUnavailable, CircuitOpen: true);
            }
        }
        catch (Exception ex)
        {
            InternalFault(ex);
            if (!failOpen) return new(decision, default, StatusCodes.Status503ServiceUnavailable);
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
            breaker.Complete(admission.Permit, failed, ttfb.GetValueOrDefault());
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
        try { breaker.Abandon(admission.Permit); }
        catch (Exception ex) { InternalFault(ex); }
    }

    internal void StreamError() => Interlocked.Increment(ref _streamErrors);

    internal void InternalFault(Exception error)
    {
        Interlocked.Increment(ref _internalErrors);
        logger.LogError(error, "Internal traffic policy failure (FailOpen={FailOpen})", failOpen);
    }

    public Telemetry Snapshot()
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
            Percentile(sample, 99), breaker.State.ToString(), limiter is RateLimiter rate ? rate.ActiveKeys : 0);
    }

    private static double Percentile(ReadOnlySpan<long> sorted, int percentile) =>
        sorted.IsEmpty ? 0 : sorted[(sorted.Length * percentile + 99) / 100 - 1] / (double)TimeSpan.TicksPerMillisecond;
}
