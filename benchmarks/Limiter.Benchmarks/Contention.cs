using BenchmarkDotNet.Attributes;
using Limiter.Core;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class Contention
{
    private const int Batch = 262_144;
    private Thread[] _workers = null!;
    private Barrier _barrier = null!;
    private RateLimiter _limiter = null!;
    private volatile bool _stopping;
    private int _denied;

    [Params(RateAlgorithm.Gcra, RateAlgorithm.TokenBucket, RateAlgorithm.SlidingWindow)]
    public RateAlgorithm Algorithm { get; set; }

    [Params(1, 4, 16, 64)]
    public int Threads { get; set; }

    [Params(false, true)]
    public bool Uniform { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _limiter = new(HotPath.Fast with { Algorithm = Algorithm });
        _barrier = new(Threads + 1);
        _workers = new Thread[Threads];
        for (int i = 0; i < Threads; i++)
        {
            int id = i;
            _workers[i] = new Thread(() => Work(id)) { IsBackground = true };
            _workers[i].Start();
        }
    }

    private void Work(int id)
    {
        uint seed = (uint)(id * 719);
        int n = Batch / Threads;
        while (true)
        {
            _barrier.SignalAndWait();
            if (_stopping) return;
            int denied = 0;
            for (int i = 0; i < n; i++)
            {
                // A permutation of 4096 identities per worker, with a different offset.
                uint key = Uniform ? (++seed * 2654435761u) & 4095 : 0;
                if (!_limiter.TryAcquire(ClientKey.FromIPv4(key)).IsAllowed) denied++;
            }
            if (denied != 0) Interlocked.Add(ref _denied, denied);
            _barrier.SignalAndWait();
        }
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public void Acquire()
    {
        _barrier.SignalAndWait();
        _barrier.SignalAndWait();
        if (_denied != 0) throw new InvalidOperationException("Rate ceiling reached during scaling test.");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stopping = true;
        _barrier.SignalAndWait();
        foreach (var thread in _workers) thread.Join();
        _barrier.Dispose();
    }
}
