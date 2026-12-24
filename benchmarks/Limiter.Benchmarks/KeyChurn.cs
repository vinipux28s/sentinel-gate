using BenchmarkDotNet.Attributes;
using Limiter.Core;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class KeyChurn
{
    private readonly RateLimiter _limiter;
    private uint _sequence;

    public KeyChurn() : this(256) { }

    internal KeyChurn(int slots) => _limiter = new(new() { MaxKeysPerShard = slots });

    [Benchmark]
    public int MillionUniqueIps()
    {
        Feed(1_000_000);
        return _limiter.ResidentKeys;
    }

    internal void Feed(int count)
    {
        for (int i = 0; i < count; i++)
        {
            // Invertible 32-bit mixer: random order, no duplicate IPs within a pass.
            uint n = ++_sequence;
            n = (n ^ (n >> 16)) * 0x7feb352d;
            n = (n ^ (n >> 15)) * 0x846ca68b;
            _limiter.TryAcquire(ClientKey.FromIPv4(n ^ (n >> 16)));
        }
    }

    internal int Resident => _limiter.ResidentKeys;
}

internal static class MemoryProfile
{
    internal static void Run(int capacity = 16_384)
    {
        if (capacity is not (16_384 or 65_536 or 131_072))
            throw new ArgumentOutOfRangeException(nameof(capacity));
        var churn = new KeyChurn(capacity / 64);
        var rows = new (int Resident, long Heap, long Rss, long Allocated)[11];
        churn.MillionUniqueIps();
        _ = Environment.WorkingSet;
        for (int i = 0; i < rows.Length; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            if (i != 0) churn.Feed(100_000);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            rows[i] = (churn.Resident, GC.GetTotalMemory(true), Environment.WorkingSet, allocated);
        }
        Console.WriteLine("additional_keys,resident,managed_bytes,rss_bytes,loop_allocated_bytes");
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            Console.WriteLine($"{i * 100_000},{row.Resident},{row.Heap},{row.Rss},{row.Allocated}");
            if (row.Resident != capacity || row.Allocated != 0)
                throw new InvalidOperationException("Capacity or allocation regression.");
        }
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 2, iterationCount: 5, invocationCount: 1)]
public class FocusedCapacity
{
    [Params(16_384, 65_536, 131_072)]
    public int Keys { get; set; }

    private KeyChurn _churn = null!;

    [GlobalSetup]
    public void Setup()
    {
        _churn = new(Keys / 64);
        _churn.MillionUniqueIps();
    }

    [Benchmark]
    public void MillionUniqueIps()
    {
        if (_churn.MillionUniqueIps() != Keys)
            throw new InvalidOperationException("Unexpected resident count.");
    }
}
