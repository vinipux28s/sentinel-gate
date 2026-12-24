using BenchmarkDotNet.Attributes;
using Limiter.Core;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 5, invocationCount: 32)]
public class Zipf
{
    private const int Size = 32768;
    private readonly (RateLimiter Limiter, ClientKey Key)[] _trace = new (RateLimiter, ClientKey)[Size];

    [Params(0, 50, 100)]
    public int DeniedPercent { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var fast = new RateLimiter(HotPath.Fast);
        var slow = new RateLimiter(new() { Limit = 1, Period = TimeSpan.FromDays(1) });
        var cumulative = new double[4096];
        double sum = 0;
        for (int i = 0; i < cumulative.Length; i++)
            cumulative[i] = sum += 1.0 / (i + 1);
        var random = new Random(73);
        for (int i = 0; i < Size; i++)
        {
            int rank = Array.BinarySearch(cumulative, random.NextDouble() * sum);
            var key = ClientKey.FromIPv4((uint)(rank < 0 ? ~rank : rank));
            var limiter = i % 2 * 50 < DeniedPercent ? slow : fast;
            limiter.TryAcquire(key);
            _trace[i] = (limiter, key);
        }
    }

    [Benchmark(OperationsPerInvoke = Size)]
    public void Acquire()
    {
        int denied = 0;
        foreach (var request in _trace)
            if (!request.Limiter.TryAcquire(request.Key).IsAllowed) denied++;
        if (denied != Size * DeniedPercent / 100) throw new InvalidOperationException("Unexpected Zipf mix.");
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 2, iterationCount: 5, invocationCount: 1)]
public class ReturningClients
{
    private const int Clients = 8192;
    private const int Pairs = 262144;
    private RateLimiter _limiter = null!;

    [Params(16384, 65536)]
    public int Capacity { get; set; }

    private sealed class FrozenClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    [IterationSetup]
    public void Setup()
    {
        _limiter = new(new() { Limit = 1, MaxKeysPerShard = Capacity / 64 }, new FrozenClock());
        for (uint i = 0; i < Clients; i++) _limiter.TryAcquire(ClientKey.FromIPv4(i));
    }

    [Benchmark(OperationsPerInvoke = Pairs * 2)]
    public int Replay()
    {
        int resets = 0;
        for (uint i = 0; i < Pairs; i++)
        {
            if (!_limiter.TryAcquire(ClientKey.FromIPv4(i + Clients)).IsAllowed)
                throw new InvalidOperationException("New client denied.");
            if (_limiter.TryAcquire(ClientKey.FromIPv4(i % Clients)).IsAllowed) resets++;
        }
        return resets;
    }

    internal static void Report()
    {
        Console.WriteLine("capacity,return_hit_fraction,active_evictions,quota_resets,requests_per_second");
        foreach (int capacity in new[] { 16384, 65536 })
        {
            var workload = new ReturningClients { Capacity = capacity };
            workload.Setup();
            workload.Replay();
            workload.Setup();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            int resets = workload.Replay();
            double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds;
            int evictions = Clients + Pairs + resets - workload._limiter.ResidentKeys;
            Console.WriteLine(FormattableString.Invariant($"{capacity},{1.0 - (double)resets / Pairs:F6},{evictions},{resets},{2 * Pairs / elapsed:F0}"));
        }
    }
}
