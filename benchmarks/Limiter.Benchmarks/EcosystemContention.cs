using System.Diagnostics;
using System.Globalization;
using System.Threading.RateLimiting;
using AspNetCoreRateLimit;
using BenchmarkDotNet.Attributes;
using Limiter.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using BuiltInTokenBucket = System.Threading.RateLimiting.TokenBucketRateLimiter;
using LimiterCore = Limiter.Core.RateLimiter;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 4, iterationCount: 10)]
public class EcosystemRate
{
    internal const int UnlimitedPermits = 1_000_000_000;
    private static readonly ResiliencePropertyKey<ClientKey> PollyKeyProperty = new("client-key");

    private readonly ClientKey _key = ClientKey.FromIPv4(0xc0000201);
    private Dictionary<ClientKey, (long Window, int Count)> _counts = null!;
    private readonly Lock _gate = new();
    private LimiterCore _gcra = null!;
    private LimiterCore _bucket = null!;
    private LimiterCore _sliding = null!;
    private BuiltInTokenBucket? _builtIn;
    private PartitionedRateLimiter<ClientKey>? _partitionedBucket;
    private PartitionedRateLimiter<ClientKey>? _partitionedSliding;
    private PartitionedRateLimiter<ClientKey>? _pollyBacking;
    private ResiliencePipeline<bool>? _pollyPipeline;
    private MemoryCache? _aspNetCache;
    private IpRateLimitProcessor? _aspNetProcessor;
    private RateLimitRule? _aspNetRule;
    private ClientRequestIdentity? _aspNetIdentity;
    private int _limit;
    private long _windowTicks;
    private long _origin;

    [Params(false, true)]
    public bool Denied { get; set; }

    private Limiter.Core.RateLimitOptions CorePolicy => Denied
        ? HotPath.Fast with { Limit = 1, Period = TimeSpan.FromDays(1), IdleTimeout = TimeSpan.FromDays(1) }
        : HotPath.Fast;

    [GlobalSetup(Targets = [nameof(LimiterCoreGcra), nameof(LimiterCoreTokenBucket), nameof(LimiterCoreSlidingWindow)])]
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

    [GlobalSetup(Target = nameof(DotNetPartitionedTokenBucket))]
    public void SetupPartitionedTokenBucket()
    {
        _partitionedBucket = CreatePartitionedBucket(Denied);
        _partitionedBucket.AttemptAcquire(_key).Dispose();
    }

    [GlobalCleanup(Target = nameof(DotNetPartitionedTokenBucket))]
    public void CleanupPartitionedTokenBucket()
    {
        _partitionedBucket?.Dispose();
        _partitionedBucket = null;
    }

    [GlobalSetup(Target = nameof(DotNetPartitionedSlidingWindow))]
    public void SetupPartitionedSlidingWindow()
    {
        _partitionedSliding = PartitionedRateLimiter.Create<ClientKey, ClientKey>(key =>
            RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
            {
                AutoReplenishment = !Denied,
                Window = Denied ? TimeSpan.FromDays(1) : TimeSpan.FromMilliseconds(200),
                PermitLimit = Denied ? 1 : UnlimitedPermits,
                SegmentsPerWindow = 2,
                QueueLimit = 0
            }));
        _partitionedSliding.AttemptAcquire(_key).Dispose();
    }

    [GlobalCleanup(Target = nameof(DotNetPartitionedSlidingWindow))]
    public void CleanupPartitionedSlidingWindow()
    {
        _partitionedSliding?.Dispose();
        _partitionedSliding = null;
    }

    [GlobalSetup(Target = nameof(DotNetSingleTokenBucket))]
    public void SetupSingleTokenBucket()
    {
        _builtIn = new(new()
        {
            AutoReplenishment = !Denied,
            ReplenishmentPeriod = Denied ? TimeSpan.FromDays(1) : TimeSpan.FromMilliseconds(100),
            TokensPerPeriod = Denied ? 1 : UnlimitedPermits,
            TokenLimit = Denied ? 1 : UnlimitedPermits,
            QueueLimit = 0
        });
        _builtIn.AttemptAcquire().Dispose();
    }

    [GlobalCleanup(Target = nameof(DotNetSingleTokenBucket))]
    public void CleanupSingleTokenBucket()
    {
        _builtIn?.Dispose();
        _builtIn = null;
    }

    [GlobalSetup(Target = nameof(PollyV8RateLimiter))]
    public void SetupPollyRateLimiter()
    {
        var backing = _pollyBacking = CreatePartitionedBucket(Denied);
        _pollyPipeline = new ResiliencePipelineBuilder<bool>()
            .AddRateLimiter(new RateLimiterStrategyOptions
            {
                RateLimiter = args =>
                {
                    args.Context.Properties.TryGetValue(PollyKeyProperty, out ClientKey key);
                    return backing.AcquireAsync(key, 1, args.Context.CancellationToken);
                }
            })
            .Build();
        ExecutePollyRate();
    }

    [GlobalCleanup(Target = nameof(PollyV8RateLimiter))]
    public void CleanupPollyRateLimiter()
    {
        _pollyPipeline = null;
        _pollyBacking?.Dispose();
        _pollyBacking = null;
    }

    [GlobalSetup(Target = nameof(AspNetCoreRateLimit))]
    public void SetupAspNetCoreRateLimit()
    {
        _aspNetCache = new MemoryCache(new MemoryCacheOptions());
        double limit = Denied ? 1 : UnlimitedPermits;
        TimeSpan span = Denied ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1);
        _aspNetRule = new RateLimitRule
        {
            Endpoint = "*",
            Period = Denied ? "24h" : "1h",
            PeriodTimespan = span,
            Limit = limit
        };
        var ipOptions = Options.Create(new IpRateLimitOptions
        {
            EnableEndpointRateLimiting = false,
            GeneralRules = [_aspNetRule]
        });
        var counterStore = new MemoryCacheRateLimitCounterStore(_aspNetCache);
        var policyStore = new MemoryCacheIpPolicyStore(_aspNetCache, ipOptions);
        var config = new RateLimitConfiguration(ipOptions, Options.Create(new ClientRateLimitOptions()));
        _aspNetProcessor = new IpRateLimitProcessor(
            ipOptions.Value, policyStore, new AsyncKeyLockProcessingStrategy(counterStore, config));
        _aspNetIdentity = new ClientRequestIdentity
        {
            ClientIp = "192.0.2.1",
            Path = "/",
            HttpVerb = "get",
            ClientId = "anon"
        };
        _limit = Denied ? 1 : int.MaxValue;
        _aspNetProcessor.ProcessRequestAsync(_aspNetIdentity, _aspNetRule).GetAwaiter().GetResult();
    }

    [GlobalCleanup(Target = nameof(AspNetCoreRateLimit))]
    public void CleanupAspNetCoreRateLimit()
    {
        _aspNetCache?.Dispose();
        _aspNetCache = null;
        _aspNetProcessor = null;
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

    internal static PartitionedRateLimiter<ClientKey> CreatePartitionedBucket(bool denied, bool autoReplenish = true) =>
        PartitionedRateLimiter.Create<ClientKey, ClientKey>(key =>
            RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
            {
                AutoReplenishment = !denied && autoReplenish,
                ReplenishmentPeriod = denied ? TimeSpan.FromDays(1) : TimeSpan.FromMilliseconds(100),
                TokensPerPeriod = denied ? 1 : UnlimitedPermits,
                TokenLimit = denied ? 1 : UnlimitedPermits,
                QueueLimit = 0
            }));

    [Benchmark(Baseline = true)]
    public bool LimiterCoreGcra() => Verify(_gcra.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool LimiterCoreTokenBucket() => Verify(_bucket.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool LimiterCoreSlidingWindow() => Verify(_sliding.TryAcquire(_key).IsAllowed);

    [Benchmark]
    public bool DotNetPartitionedTokenBucket()
    {
        using var lease = _partitionedBucket!.AttemptAcquire(_key);
        return Verify(lease.IsAcquired);
    }

    [Benchmark]
    public bool DotNetPartitionedSlidingWindow()
    {
        using var lease = _partitionedSliding!.AttemptAcquire(_key);
        return Verify(lease.IsAcquired);
    }

    [Benchmark]
    public bool DotNetSingleTokenBucket()
    {
        using var lease = _builtIn!.AttemptAcquire();
        return Verify(lease.IsAcquired);
    }

    [Benchmark]
    public bool PollyV8RateLimiter() => Verify(ExecutePollyRate());

    [Benchmark]
    public bool AspNetCoreRateLimit()
    {
        RateLimitCounter counter = _aspNetProcessor!
            .ProcessRequestAsync(_aspNetIdentity!, _aspNetRule!)
            .GetAwaiter()
            .GetResult();
        return Verify(counter.Count <= _limit);
    }

    [Benchmark]
    public bool LockedDictionary() => Verify(AcquireUnderLock());

    private bool ExecutePollyRate()
    {
        ResilienceContext context = ResilienceContextPool.Shared.Get();
        context.Properties.Set(PollyKeyProperty, _key);
        Outcome<bool> outcome = _pollyPipeline!.ExecuteOutcomeAsync(
            static (_, _) => Outcome.FromResultAsValueTask(true), context, 0).GetAwaiter().GetResult();
        ResilienceContextPool.Shared.Return(context);
        return outcome.Exception is null && outcome.Result;
    }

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
        ? allowed : throw new InvalidOperationException("Unexpected decision in ecosystem rate benchmark.");
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 4, iterationCount: 10)]
public class EcosystemBreaker
{
    private readonly CircuitBreaker _closed = new(new());
    private readonly CircuitBreaker _open = new(new() { MinimumCalls = 1, OpenDuration = TimeSpan.FromHours(1) });
    private ResiliencePipeline<bool> _pollyClosed = null!;
    private ResiliencePipeline<bool> _pollyOpen = null!;

    [GlobalSetup]
    public void Setup()
    {
        if (_open.TryEnter(out var permit))
            _open.Complete(permit, true, TimeSpan.Zero);

        _pollyClosed = CreatePollyBreaker(minimumThroughput: 20);
        _pollyOpen = CreatePollyBreaker(minimumThroughput: 2);
        for (int i = 0; i < 2; i++)
            ExecutePolly(_pollyOpen, succeed: false);
    }

    internal static ResiliencePipeline<bool> CreatePollyBreaker(int minimumThroughput) =>
        new ResiliencePipelineBuilder<bool>()
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions<bool>
            {
                FailureRatio = 0.5,
                MinimumThroughput = minimumThroughput,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromHours(1),
                ShouldHandle = static args =>
                    ValueTask.FromResult(args.Outcome.Exception is not null || !args.Outcome.Result)
            })
            .Build();

    internal static bool ExecutePolly(ResiliencePipeline<bool> pipeline, bool succeed)
    {
        ResilienceContext context = ResilienceContextPool.Shared.Get();
        Outcome<bool> outcome = pipeline.ExecuteOutcomeAsync(
            static (_, ok) => Outcome.FromResultAsValueTask(ok), context, succeed).GetAwaiter().GetResult();
        ResilienceContextPool.Shared.Return(context);
        return outcome.Exception is null && outcome.Result;
    }

    [Benchmark(Baseline = true)]
    public bool LimiterCoreAdmitAndRecord()
    {
        if (!_closed.TryEnter(out var permit)) return false;
        _closed.Complete(permit, false, TimeSpan.FromMilliseconds(10));
        return true;
    }

    [Benchmark]
    public bool LimiterCoreAdmitTimestampAndRecord()
    {
        if (!_closed.TryEnter(out var permit)) return false;
        long start = TimeProvider.System.GetTimestamp();
        _closed.Complete(permit, false, TimeProvider.System.GetElapsedTime(start));
        return true;
    }

    [Benchmark]
    public bool LimiterCoreRejectOpen() => _open.TryEnter(out _);

    [Benchmark]
    public bool PollyV8AdmitAndRecord() => ExecutePolly(_pollyClosed, succeed: true);

    [Benchmark]
    public bool PollyV8RejectOpen() => ExecutePolly(_pollyOpen, succeed: true);
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 7, invocationCount: 2)]
public class BreakerContention
{
    private const int BatchSize = 65_536;

    [Params(1, 4, 16)]
    public int Threads { get; set; }

    private BreakerWorkerBatch _limiterClosed = null!;
    private BreakerWorkerBatch _limiterOpen = null!;
    private BreakerWorkerBatch _pollyClosed = null!;
    private BreakerWorkerBatch _pollyOpen = null!;

    [GlobalSetup(Target = nameof(LimiterClosed))]
    public void SetupLimiterClosed()
    {
        var breaker = new CircuitBreaker(new());
        _limiterClosed = new(Threads, BatchSize, expectedAdmitted: BatchSize, () =>
        {
            if (!breaker.TryEnter(out var permit)) return false;
            long start = TimeProvider.System.GetTimestamp();
            breaker.Complete(permit, false, TimeProvider.System.GetElapsedTime(start));
            return true;
        });
    }

    [GlobalCleanup(Target = nameof(LimiterClosed))]
    public void CleanupLimiterClosed() => _limiterClosed.Stop();

    [GlobalSetup(Target = nameof(LimiterOpen))]
    public void SetupLimiterOpen()
    {
        var breaker = new CircuitBreaker(new() { MinimumCalls = 1, OpenDuration = TimeSpan.FromHours(1) });
        if (breaker.TryEnter(out var permit)) breaker.Complete(permit, true, TimeSpan.Zero);
        _limiterOpen = new(Threads, BatchSize, expectedAdmitted: 0, () => breaker.TryEnter(out _));
    }

    [GlobalCleanup(Target = nameof(LimiterOpen))]
    public void CleanupLimiterOpen() => _limiterOpen.Stop();

    [GlobalSetup(Target = nameof(PollyClosed))]
    public void SetupPollyClosed()
    {
        ResiliencePipeline<bool> pipeline = EcosystemBreaker.CreatePollyBreaker(minimumThroughput: 20);
        _pollyClosed = new(Threads, BatchSize, expectedAdmitted: BatchSize,
            () => EcosystemBreaker.ExecutePolly(pipeline, succeed: true));
    }

    [GlobalCleanup(Target = nameof(PollyClosed))]
    public void CleanupPollyClosed() => _pollyClosed.Stop();

    [GlobalSetup(Target = nameof(PollyOpen))]
    public void SetupPollyOpen()
    {
        ResiliencePipeline<bool> pipeline = EcosystemBreaker.CreatePollyBreaker(minimumThroughput: 2);
        for (int i = 0; i < 2; i++) EcosystemBreaker.ExecutePolly(pipeline, succeed: false);
        _pollyOpen = new(Threads, BatchSize, expectedAdmitted: 0,
            () => EcosystemBreaker.ExecutePolly(pipeline, succeed: true));
    }

    [GlobalCleanup(Target = nameof(PollyOpen))]
    public void CleanupPollyOpen() => _pollyOpen.Stop();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void LimiterClosed() => _limiterClosed.Run();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void LimiterOpen() => _limiterOpen.Run();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void PollyClosed() => _pollyClosed.Run();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void PollyOpen() => _pollyOpen.Run();
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 7, invocationCount: 2)]
public class PartitionedContention
{
    private const int BatchSize = WorkerBatch.Size;

    [Params(1, 4, 16)]
    public int Threads { get; set; }

    [Params(false, true)]
    public bool Uniform { get; set; }

    private WorkerBatch? _gcraBatch;
    private WorkerBatch? _bucketBatch;
    private PartitionedRateLimiter<ClientKey>? _partitioned;
    private Thread[]? _workers;
    private Barrier? _barrier;
    private volatile bool _stopping;
    private int _denied;

    [GlobalSetup(Target = nameof(LimiterCoreGcra))]
    public void SetupGcra()
    {
        _gcraBatch = new WorkerBatch();
        _gcraBatch.Start(RateAlgorithm.Gcra, Threads, Uniform);
    }

    [GlobalCleanup(Target = nameof(LimiterCoreGcra))]
    public void CleanupGcra()
    {
        _gcraBatch?.Stop();
        _gcraBatch = null;
    }

    [GlobalSetup(Target = nameof(LimiterCoreTokenBucket))]
    public void SetupTokenBucket()
    {
        _bucketBatch = new WorkerBatch();
        _bucketBatch.Start(RateAlgorithm.TokenBucket, Threads, Uniform);
    }

    [GlobalCleanup(Target = nameof(LimiterCoreTokenBucket))]
    public void CleanupTokenBucket()
    {
        _bucketBatch?.Stop();
        _bucketBatch = null;
    }

    [GlobalSetup(Target = nameof(DotNetPartitionedTokenBucket))]
    public void SetupPartitioned()
    {
        _stopping = false;
        _denied = 0;
        _partitioned = EcosystemRate.CreatePartitionedBucket(denied: false);
        _partitioned.AttemptAcquire(ClientKey.FromIPv4(0)).Dispose();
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
        int n = BatchSize / _workers!.Length;
        while (true)
        {
            _barrier!.SignalAndWait();
            if (_stopping) return;
            int denied = 0;
            for (int i = 0; i < n; i++)
            {
                uint key = Uniform ? (++seed * 2654435761u) & 4095 : 0;
                using var lease = _partitioned!.AttemptAcquire(ClientKey.FromIPv4(key));
                if (!lease.IsAcquired) denied++;
            }
            if (denied != 0) Interlocked.Add(ref _denied, denied);
            _barrier.SignalAndWait();
        }
    }

    [GlobalCleanup(Target = nameof(DotNetPartitionedTokenBucket))]
    public void CleanupPartitioned()
    {
        if (_barrier is not null && _workers is not null)
        {
            _stopping = true;
            _barrier.SignalAndWait();
            foreach (var thread in _workers) thread.Join();
            _barrier.Dispose();
        }
        _partitioned?.Dispose();
        _partitioned = null;
        _workers = null;
        _barrier = null;
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public void LimiterCoreGcra() => _gcraBatch!.Run();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void LimiterCoreTokenBucket() => _bucketBatch!.Run();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void DotNetPartitionedTokenBucket()
    {
        _barrier!.SignalAndWait();
        _barrier.SignalAndWait();
        if (_denied != 0) throw new InvalidOperationException("Unexpected denial in partitioned contention.");
    }
}

internal sealed class BreakerWorkerBatch
{
    private readonly Thread[] _workers;
    private readonly Barrier _barrier;
    private readonly Func<bool> _action;
    private readonly int _batchSize;
    private readonly int _expectedAdmitted;
    private volatile bool _stopping;
    private int _admitted;

    internal BreakerWorkerBatch(int threads, int batchSize, int expectedAdmitted, Func<bool> action)
    {
        _batchSize = batchSize;
        _expectedAdmitted = expectedAdmitted;
        _action = action;
        _barrier = new(threads + 1);
        _workers = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            _workers[i] = new Thread(Work) { IsBackground = true };
            _workers[i].Start();
        }
    }

    private void Work()
    {
        int n = _batchSize / _workers.Length;
        while (true)
        {
            _barrier.SignalAndWait();
            if (_stopping) return;
            int ok = 0;
            for (int i = 0; i < n; i++)
                if (_action()) ok++;
            if (ok != 0) Interlocked.Add(ref _admitted, ok);
            _barrier.SignalAndWait();
        }
    }

    internal void Run()
    {
        _barrier.SignalAndWait();
        _barrier.SignalAndWait();
        if (_admitted != _expectedAdmitted)
            throw new InvalidOperationException($"Expected {_expectedAdmitted} admissions, got {_admitted}.");
        _admitted = 0;
    }

    internal void Stop()
    {
        _stopping = true;
        _barrier.SignalAndWait();
        foreach (var thread in _workers) thread.Join();
        _barrier.Dispose();
    }
}

internal static class EcosystemChurn
{
    private const int UniqueIps = 200_000;

    internal static void Report()
    {
        Console.WriteLine("library,unique_ips,median_rps,allocated_bytes_per_op,retained_heap_bytes");
        MeasureLimiterCore();
        MeasureDotNetPartitioned();
        MeasureAspNetCoreRateLimit();
    }

    private static uint Mix(uint sequence)
    {
        uint n = sequence;
        n = (n ^ (n >> 16)) * 0x7feb352d;
        n = (n ^ (n >> 15)) * 0x846ca68b;
        return n ^ (n >> 16);
    }

    private static void MeasureLimiterCore()
    {
        var limiter = new LimiterCore(new());
        // Fill the 65,536-slot preallocated store once during warmup so steady-state churn is measured.
        for (uint i = 1; i <= 100_000; i++)
            limiter.TryAcquire(ClientKey.FromIPv4(Mix(i)));

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        var rpsSamples = new double[5];
        long allocatedPerOp = 0;
        uint seq = 100_000;
        for (int run = 0; run < rpsSamples.Length; run++)
        {
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < UniqueIps; i++)
                limiter.TryAcquire(ClientKey.FromIPv4(Mix(++seq)));
            double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            rpsSamples[run] = UniqueIps / elapsed;
            allocatedPerOp = allocDelta / UniqueIps;
        }
        Array.Sort(rpsSamples);
        long retained = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(limiter);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Limiter.Core (65536 cap),{UniqueIps},{rpsSamples[2]:F0},{allocatedPerOp},{retained}"));
    }

    private static void MeasureDotNetPartitioned()
    {
        // AutoReplenishment disabled during high-cardinality churn so 200k live OS/ThreadPool
        // timers do not starve the runner; measures partition table + limiter instance growth.
        var rpsSamples = new double[3];
        long allocatedPerOp = 0;
        long retained = 0;
        for (int run = 0; run < rpsSamples.Length; run++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            long baseHeap = GC.GetTotalMemory(forceFullCollection: true);
            using var limiter = EcosystemRate.CreatePartitionedBucket(denied: false, autoReplenish: false);
            limiter.AttemptAcquire(ClientKey.FromIPv4(0)).Dispose();

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (uint i = 1; i <= UniqueIps; i++)
                limiter.AttemptAcquire(ClientKey.FromIPv4(Mix(i))).Dispose();
            double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            rpsSamples[run] = UniqueIps / elapsed;
            allocatedPerOp = allocDelta / UniqueIps;
            retained = Math.Max(0L, GC.GetTotalMemory(forceFullCollection: true) - baseHeap);
            GC.KeepAlive(limiter);
        }
        Array.Sort(rpsSamples);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"System.Threading.RateLimiting Partitioned,{UniqueIps},{rpsSamples[1]:F0},{allocatedPerOp},{retained}"));
    }

    private static void MeasureAspNetCoreRateLimit()
    {
        const int sampleIps = 50_000;
        string[] ipStrings = new string[sampleIps];
        for (uint i = 0; i < sampleIps; i++)
        {
            uint ip = Mix(i + 1);
            ipStrings[i] = $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}";
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long baseHeap = GC.GetTotalMemory(forceFullCollection: true);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var rule = new RateLimitRule
        {
            Endpoint = "*",
            Period = "2m",
            PeriodTimespan = TimeSpan.FromMinutes(2),
            Limit = 10
        };
        var ipOptions = Options.Create(new IpRateLimitOptions
        {
            EnableEndpointRateLimiting = false,
            GeneralRules = [rule]
        });
        var counterStore = new MemoryCacheRateLimitCounterStore(cache);
        var policyStore = new MemoryCacheIpPolicyStore(cache, ipOptions);
        var config = new RateLimitConfiguration(ipOptions, Options.Create(new ClientRateLimitOptions()));
        var processor = new IpRateLimitProcessor(
            ipOptions.Value, policyStore, new AsyncKeyLockProcessingStrategy(counterStore, config));

        processor.ProcessRequestAsync(new ClientRequestIdentity
        {
            ClientIp = "127.0.0.1", Path = "/", HttpVerb = "get", ClientId = "anon"
        }, rule).GetAwaiter().GetResult();

        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < sampleIps; i++)
        {
            var id = new ClientRequestIdentity
            {
                ClientIp = ipStrings[i], Path = "/", HttpVerb = "get", ClientId = "anon"
            };
            processor.ProcessRequestAsync(id, rule).GetAwaiter().GetResult();
        }
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        long retained = Math.Max(0L, GC.GetTotalMemory(forceFullCollection: true) - baseHeap);
        GC.KeepAlive(processor);
        GC.KeepAlive(cache);
        // Report actual sampleIps count and normalized per-op allocation + extrapolated 200k retained note in CSV.
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"AspNetCoreRateLimit (MemoryCache),{sampleIps},{sampleIps / elapsed:F0},{allocDelta / sampleIps},{retained}"));
    }
}
