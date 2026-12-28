using BenchmarkDotNet.Attributes;
using Limiter.Core;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 7, invocationCount: 16)]
public class Zipf
{
    private const int Size = 32768;
    private const int DistinctKeys = 4096;
    private readonly ClientKey[] _trace = new ClientKey[Size];
    private SteppingClock _clock = null!;
    private RateLimiter _limiter = null!;
    private int _expectedDenied;

    [Params(0, 50, 100)]
    public int DeniedPercent { get; set; }

    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void AdvanceMs(long ms) => _ticks += ms * TimeSpan.TicksPerMillisecond;
    }

    [GlobalSetup]
    public void Setup()
    {
        _clock = new SteppingClock();
        var cumulative = new double[DistinctKeys];
        double sum = 0;
        for (int i = 0; i < cumulative.Length; i++)
            cumulative[i] = sum += 1.0 / (i + 1);

        var random = new Random(73);
        var hits = new int[DistinctKeys];
        for (int i = 0; i < Size; i++)
        {
            int rank = Array.BinarySearch(cumulative, random.NextDouble() * sum);
            int id = rank < 0 ? ~rank : rank;
            if (id >= DistinctKeys) id = DistinctKeys - 1;
            hits[id]++;
            _trace[i] = ClientKey.FromIPv4((uint)id);
        }

        if (DeniedPercent == 0)
        {
            _limiter = new(new() { Limit = 65_535, Period = TimeSpan.FromMilliseconds(1), IdleTimeout = TimeSpan.FromMinutes(2) }, _clock);
            _expectedDenied = 0;
        }
        else if (DeniedPercent == 100)
        {
            _limiter = new(new() { Limit = 1, Period = TimeSpan.FromDays(1), IdleTimeout = TimeSpan.FromDays(1) }, _clock);
            _expectedDenied = Size;
        }
        else
        {
            // Calibrate one single-limiter per-key burst so natural Zipf hot-key bursts produce ~50% denials.
            int bestLimit = 1;
            int bestDiff = int.MaxValue;
            int bestDenied = 0;
            int target = Size / 2;
            for (int candidate = 1; candidate <= 512; candidate++)
            {
                int denied = 0;
                for (int k = 0; k < DistinctKeys; k++)
                    if (hits[k] > candidate) denied += hits[k] - candidate;
                int diff = Math.Abs(denied - target);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestLimit = candidate;
                    bestDenied = denied;
                }
            }
            _limiter = new(new() { Limit = bestLimit, Burst = bestLimit, Period = TimeSpan.FromMilliseconds(1), IdleTimeout = TimeSpan.FromMinutes(2) }, _clock);
            _expectedDenied = bestDenied;
        }

        // Pre-warm all keys present in the Zipf trace so Steady-State decisions measure resident lookups.
        for (int k = 0; k < DistinctKeys; k++)
            if (hits[k] > 0) _limiter.TryAcquire(ClientKey.FromIPv4((uint)k));
    }

    [Benchmark(OperationsPerInvoke = Size)]
    public void Acquire()
    {
        if (DeniedPercent != 100) _clock.AdvanceMs(1);
        int denied = 0;
        for (int i = 0; i < Size; i++)
            if (!_limiter.TryAcquire(_trace[i]).IsAllowed) denied++;
        if (denied != _expectedDenied)
            throw new InvalidOperationException($"Unexpected Zipf mix: expected {_expectedDenied} denials, got {denied}.");
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class MidBurst
{
    // 3 requests/sec (10,000,000 / 3 ticks per permit) with Burst = 8.
    // Stepping [3,333,333, 3,333,333, 3,333,334] sums to 10,000,000 ticks every 3 calls
    // (zero cumulative drift across unlimited invocations) while keeping active fractional
    // credit/debt (0 < debt < tolerance, Remaining strictly 3 or 4).
    private readonly ClientKey _key = ClientKey.FromIPv4(0xc0000201);
    private SteppingClock _clock = null!;
    private RateLimiter _gcra = null!;
    private RateLimiter _bucket = null!;

    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        private int _phase;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;

        public void StepExactThirdSecond()
        {
            if (++_phase == 3)
            {
                _phase = 0;
                _ticks += 3_333_334;
            }
            else
            {
                _ticks += 3_333_333;
            }
        }
    }

    [GlobalSetup]
    public void Setup()
    {
        _clock = new SteppingClock();
        var options = new RateLimitOptions
        {
            Limit = 3,
            Period = TimeSpan.FromSeconds(1),
            Burst = 8,
            IdleTimeout = TimeSpan.FromDays(7)
        };
        _gcra = new(options, _clock);
        _bucket = new(options with { Algorithm = RateAlgorithm.TokenBucket }, _clock);
        // Spend half the burst so every paced call operates mid-burst with fractional state.
        for (int i = 0; i < 4; i++)
        {
            _gcra.TryAcquire(_key);
            _bucket.TryAcquire(_key);
        }
    }

    [Benchmark]
    public int GcraPartialDebt()
    {
        _clock.StepExactThirdSecond();
        var decision = _gcra.TryAcquire(_key);
        if (!decision.IsAllowed || decision.Remaining is < 3 or > 5)
            throw new InvalidOperationException($"Expected mid-burst GCRA state, got Remaining={decision.Remaining}.");
        return decision.Remaining;
    }

    [Benchmark]
    public int TokenBucketFractionalCarry()
    {
        _clock.StepExactThirdSecond();
        var decision = _bucket.TryAcquire(_key);
        if (!decision.IsAllowed || decision.Remaining is < 3 or > 5)
            throw new InvalidOperationException($"Expected mid-burst TokenBucket state, got Remaining={decision.Remaining}.");
        return decision.Remaining;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10, invocationCount: 1)]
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
        Console.WriteLine("capacity,return_hit_fraction,active_evictions,quota_resets,median_rps,min_rps,max_rps");
        foreach (int capacity in new[] { 16384, 65536 })
        {
            var workload = new ReturningClients { Capacity = capacity };
            for (int warmup = 0; warmup < 3; warmup++)
            {
                workload.Setup();
                workload.Replay();
            }

            var samples = new double[7];
            int resets = 0;
            int evictions = 0;
            for (int run = 0; run < samples.Length; run++)
            {
                workload.Setup();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                resets = workload.Replay();
                double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds;
                evictions = Clients + Pairs + resets - workload._limiter.ResidentKeys;
                samples[run] = 2 * Pairs / elapsed;
            }
            Array.Sort(samples);
            double median = samples[samples.Length / 2];
            Console.WriteLine(FormattableString.Invariant(
                $"{capacity},{1.0 - (double)resets / Pairs:F6},{evictions},{resets},{median:F0},{samples[0]:F0},{samples[^1]:F0}"));
        }
    }
}
