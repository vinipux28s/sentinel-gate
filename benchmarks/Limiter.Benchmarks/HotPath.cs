using BenchmarkDotNet.Attributes;
using Limiter.Core;
using BuiltInTokenBucket = System.Threading.RateLimiting.TokenBucketRateLimiter;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 5, iterationCount: 12)]
public class HotPath
{
    private const int UnlimitedFrameworkPermits = 1_000_000_000;

    internal static readonly RateLimitOptions Fast = new()
    {
        Limit = 65_535,
        Period = TimeSpan.FromMilliseconds(1)
    };

    private readonly ClientKey _key = ClientKey.FromIPv4(0xc0000201);
    private Dictionary<ClientKey, (long Window, int Count)> _counts = null!;
    private readonly Lock _gate = new();
    private RateLimiter _gcra = null!;
    private RateLimiter _bucket = null!;
    private RateLimiter _sliding = null!;
    private BuiltInTokenBucket? _builtIn;
    private int _limit;
    private long _windowTicks;
    private long _origin;

    [Params(false, true)]
    public bool Denied { get; set; }

    private RateLimitOptions CorePolicy => Denied
        ? Fast with { Limit = 1, Period = TimeSpan.FromDays(1), IdleTimeout = TimeSpan.FromDays(1) }
        : Fast;

    // Isolate target setups so FrameworkTokenBucket's replenishment timer never runs
    // during Limiter.Core or LockedDictionary measurements.
    [GlobalSetup(Targets = [nameof(Gcra), nameof(TokenBucket), nameof(SlidingWindow)])]
    public void SetupCore()
    {
        var policy = CorePolicy;
        _gcra = new(policy);
        _bucket = new(policy with { Algorithm = RateAlgorithm.TokenBucket });
        _sliding = new(policy with { Algorithm = RateAlgorithm.SlidingWindow });
        _gcra.TryAcquire(_key);
        _bucket.TryAcquire(_key);
        _sliding.TryAcquire(_key);
    }

    [GlobalSetup(Target = nameof(FrameworkTokenBucket))]
    public void SetupFramework()
    {
        _builtIn = new(new()
        {
            AutoReplenishment = !Denied,
            ReplenishmentPeriod = Denied ? TimeSpan.FromDays(1) : TimeSpan.FromMilliseconds(100),
            TokensPerPeriod = Denied ? 1 : UnlimitedFrameworkPermits,
            TokenLimit = Denied ? 1 : UnlimitedFrameworkPermits,
            QueueLimit = 0
        });
        _builtIn.AttemptAcquire().Dispose();
    }

    [GlobalCleanup(Target = nameof(FrameworkTokenBucket))]
    public void CleanupFramework()
    {
        _builtIn?.Dispose();
        _builtIn = null;
    }

    [GlobalSetup(Target = nameof(LockedDictionary))]
    public void SetupLockedDictionary()
    {
        _counts = [];
        _limit = Denied ? 1 : int.MaxValue;
        _windowTicks = (long)(TimeProvider.System.TimestampFrequency * (Denied ? 86_400d : 3_600d));
        _origin = TimeProvider.System.GetTimestamp();
        AcquireUnderLock();
    }

    [Benchmark(Baseline = true)]
    public bool Gcra() => Verify(_gcra.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool TokenBucket() => Verify(_bucket.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool SlidingWindow() => Verify(_sliding.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool FrameworkTokenBucket()
    {
        using var lease = _builtIn!.AttemptAcquire();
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
        if (_open.TryEnter(out var permit))
            _open.Complete(permit, true, TimeSpan.Zero);
    }

    [Benchmark]
    public bool AdmitAndRecord()
    {
        if (!_closed.TryEnter(out var permit)) return false;
        _closed.Complete(permit, false, TimeSpan.FromMilliseconds(10));
        return true;
    }

    [Benchmark]
    public bool AdmitTimestampAndRecord()
    {
        if (!_closed.TryEnter(out var permit)) return false;
        long start = TimeProvider.System.GetTimestamp();
        _closed.Complete(permit, false, TimeProvider.System.GetElapsedTime(start));
        return true;
    }

    [Benchmark]
    public bool RejectOpen() => _open.TryEnter(out _);
}
