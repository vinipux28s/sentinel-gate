using BenchmarkDotNet.Attributes;
using Limiter.Core;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class Contention
{
    [Params(RateAlgorithm.Gcra, RateAlgorithm.TokenBucket, RateAlgorithm.SlidingWindow)]
    public RateAlgorithm Algorithm { get; set; }

    [Params(1, 4, 16, 64)]
    public int Threads { get; set; }

    [Params(false, true)]
    public bool Uniform { get; set; }

    private readonly WorkerBatch _batch = new();

    [GlobalSetup]
    public void Setup() => _batch.Start(Algorithm, Threads, Uniform);

    [Benchmark(OperationsPerInvoke = WorkerBatch.Size)]
    public void Acquire() => _batch.Run();

    [GlobalCleanup]
    public void Cleanup() => _batch.Stop();
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 7, invocationCount: 2)]
public class FocusedHotKey
{
    [Params(1, 4, 16, 64)]
    public int Threads { get; set; }

    private readonly WorkerBatch _batch = new();

    [GlobalSetup]
    public void Setup() => _batch.Start(RateAlgorithm.Gcra, Threads, false);

    [Benchmark(OperationsPerInvoke = WorkerBatch.Size)]
    public void Acquire() => _batch.Run();

    [GlobalCleanup]
    public void Cleanup() => _batch.Stop();
}

internal sealed class WorkerBatch
{
    internal const int Size = 262_144;
    private Thread[] _workers = null!;
    private Barrier _barrier = null!;
    private RateLimiter _limiter = null!;
    private volatile bool _stopping;
    private int _denied;

    private bool _uniform;

    internal void Start(RateAlgorithm algorithm, int threads, bool uniform)
    {
        _uniform = uniform;
        _limiter = new(HotPath.Fast with { Algorithm = algorithm });
        _limiter.TryAcquire(ClientKey.FromIPv4(0));
        _barrier = new(threads + 1);
        _workers = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            int id = i;
            _workers[i] = new Thread(() => Work(id)) { IsBackground = true };
            _workers[i].Start();
        }
    }

    private void Work(int id)
    {
        uint seed = (uint)(id * 719);
        int n = Size / _workers.Length;
        while (true)
        {
            _barrier.SignalAndWait();
            if (_stopping) return;
            int denied = 0;
            for (int i = 0; i < n; i++)
            {
                // A permutation of 4096 identities per worker, with a different offset.
                uint key = _uniform ? (++seed * 2654435761u) & 4095 : 0;
                if (!_limiter.TryAcquire(ClientKey.FromIPv4(key)).IsAllowed) denied++;
            }
            if (denied != 0) Interlocked.Add(ref _denied, denied);
            _barrier.SignalAndWait();
        }
    }

    internal void Run()
    {
        _barrier.SignalAndWait();
        _barrier.SignalAndWait();
        if (_denied != 0) throw new InvalidOperationException("Rate ceiling reached during scaling test.");
    }

    internal void Stop()
    {
        _stopping = true;
        _barrier.SignalAndWait();
        foreach (var thread in _workers) thread.Join();
        _barrier.Dispose();
    }
}
