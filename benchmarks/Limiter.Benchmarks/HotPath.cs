using BenchmarkDotNet.Attributes;
using Limiter.Core;
using BuiltIn = System.Threading.RateLimiting.TokenBucketRateLimiter;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 5, iterationCount: 12)]
public class HotPath
{
    internal static readonly RateLimitOptions Fast = new()
    {
        Limit = 65_535,
        Period = TimeSpan.FromMilliseconds(1)
    };

    private readonly ClientKey _key = ClientKey.FromIPv4(0xc0000201);
    private readonly Dictionary<ClientKey, (long Window, int Count)> _counts = [];
    private readonly Lock _gate = new();
    private RateLimiter _gcra = null!;
    private RateLimiter _bucket = null!;
    private RateLimiter _sliding = null!;
    private BuiltIn _builtIn = null!;
    private int _limit;
    private long _windowTicks;
    private readonly long _origin = TimeProvider.System.GetTimestamp();

    [Params(false, true)]
    public bool Denied { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var policy = Denied
            ? Fast with { Limit = 1, Period = TimeSpan.FromDays(1), IdleTimeout = TimeSpan.FromDays(1) }
            : Fast;
        _limit = policy.Limit;
        _windowTicks = (long)(TimeProvider.System.TimestampFrequency * policy.Period.TotalSeconds);
        _gcra = new(policy);
        _bucket = new(policy with { Algorithm = RateAlgorithm.TokenBucket });
        _sliding = new(policy with { Algorithm = RateAlgorithm.SlidingWindow });
        // The framework timer is independent of request scheduling. Leave headroom for
        // timer jitter while keeping the same nominal rate as the three keyed limiters.
        _builtIn = new(new()
        {
            AutoReplenishment = !Denied,
            ReplenishmentPeriod = policy.Period,
            TokensPerPeriod = _limit,
            TokenLimit = Denied ? 1 : 5_000_000,
            QueueLimit = 0
        });
        _gcra.TryAcquire(_key);
        _bucket.TryAcquire(_key);
        _sliding.TryAcquire(_key);
        _builtIn.AttemptAcquire().Dispose();
        AcquireUnderLock();
    }

    [GlobalCleanup]
    public void Cleanup() => _builtIn.Dispose();

    [Benchmark(Baseline = true)]
    public bool Gcra() => Verify(_gcra.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool TokenBucket() => Verify(_bucket.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool SlidingWindow() => Verify(_sliding.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool FrameworkTokenBucket()
    {
        using var lease = _builtIn.AttemptAcquire();
        return Verify(lease.IsAcquired);
    }

    [Benchmark]
    public bool LockedDictionary() => Verify(AcquireUnderLock());

    private bool AcquireUnderLock()
    {
        lock (_gate)
        {
            long window = (TimeProvider.System.GetTimestamp() - _origin) / _windowTicks;
            _counts.TryGetValue(_key, out var old);
            int count = old.Window == window ? old.Count : 0;
            if (count >= _limit) return false;
            _counts[_key] = (window, count + 1);
            return true;
        }
    }

    private bool Verify(bool allowed) => allowed != Denied
        ? allowed : throw new InvalidOperationException("Unexpected decision in hot path measurement.");
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 5, iterationCount: 12)]
public class BreakerPath
{
    private readonly CircuitBreaker _closed = new(new());
    private readonly CircuitBreaker _open = new(new() { MinimumCalls = 1, OpenDuration = TimeSpan.FromHours(1) });

    [GlobalSetup]
    public void Setup()
    {
        _open.TryEnter(out var permit);
        _open.Complete(permit, true, TimeSpan.Zero);
    }

    [Benchmark]
    public void AdmitAndRecord()
    {
        _closed.TryEnter(out var permit);
        _closed.Complete(permit, false, TimeSpan.FromMilliseconds(10));
    }

    [Benchmark]
    public bool RejectOpen() => _open.TryEnter(out _);
}
