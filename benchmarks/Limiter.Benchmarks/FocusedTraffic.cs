using BenchmarkDotNet.Attributes;
using Limiter.Core;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 7, invocationCount: 128)]
public class FocusedTraffic
{
    private const int Keys = 4096;
    private readonly RateLimiter _fast = new(HotPath.Fast);
    private readonly RateLimiter _slow = new(new() { Limit = 1, Period = TimeSpan.FromDays(1) });
    private readonly RateLimiter[] _routes = new RateLimiter[Keys];

    [Params(0, 50, 100)]
    public int DeniedPercent { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        for (int i = 0; i < Keys; i++)
        {
            _routes[i] = i % 2 * 50 < DeniedPercent ? _slow : _fast;
            _routes[i].TryAcquire(ClientKey.FromIPv4((uint)i));
        }
    }

    [Benchmark(OperationsPerInvoke = Keys)]
    public void Uniform()
    {
        int denied = 0;
        for (int i = 0; i < Keys; i++)
            if (!_routes[i].TryAcquire(ClientKey.FromIPv4((uint)i)).IsAllowed) denied++;
        if (denied != Keys * DeniedPercent / 100)
            throw new InvalidOperationException("Unexpected traffic mix.");
    }
}
