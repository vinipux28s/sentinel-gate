using Limiter.Core;

namespace Limiter.Tests;

public sealed class AuditTests
{
    public static IEnumerable<object[]> Cases =>
        from algorithm in Enum.GetValues<RateAlgorithm>()
        from threads in new[] { 2, 4, 8, 16, 32 }
        select new object[] { algorithm, threads };

    [Theory, MemberData(nameof(Cases))]
    public async Task EveryRefillConservesQuota(RateAlgorithm algorithm, int threads)
    {
        const int rounds = 12;
        var clock = new ManualClock();
        var limiter = new RateLimiter(new() { Algorithm = algorithm, Limit = 31 }, clock);
        var counts = new int[rounds];
        using var phase = new Barrier(threads, _ => clock.AdvanceMs(2000));
        await Contention.Run(_ =>
        {
            for (int round = 0; round < rounds; round++)
            {
                for (int i = 0; i < 256; i++)
                    if (limiter.TryAcquire(default).IsAllowed) Interlocked.Increment(ref counts[round]);
                if (!phase.SignalAndWait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            }
        }, threads);
        Assert.All(counts, n => Assert.Equal(31, n));
    }

    [Theory]
    [InlineData(RateAlgorithm.Gcra)]
    [InlineData(RateAlgorithm.TokenBucket)]
    [InlineData(RateAlgorithm.SlidingWindow)]
    public async Task ReuseDuringExpiryNeverChargesAFreshIdentity(RateAlgorithm algorithm)
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(new()
        {
            Algorithm = algorithm, ShardCount = 1, MaxKeysPerShard = 4,
            Limit = 1, Period = TimeSpan.FromDays(1), IdleTimeout = TimeSpan.FromMilliseconds(2)
        }, clock);
        await Contention.Run(id =>
        {
            for (uint i = 0; i < 5000; i++)
            {
                if (id == 0 && i % 16 == 0) clock.AdvanceMs(1);
                bool fresh = id >= 4;
                var key = fresh ? new ClientKey((ulong)id, i) : new ClientKey(0, i % 2);
                var result = limiter.TryAcquire(key);
                if (fresh) Assert.True(result.IsAllowed);
                Assert.Equal(0, result.Remaining);
                Assert.Equal(result.IsAllowed, result.RetryAfterMs == 0);
            }
        }, 12);
        Assert.Equal(4, limiter.ResidentKeys);
    }

    [Fact]
    public void FullScaleRetainsFractionalDebtAcrossSignedWrap()
    {
        const int rate = 65535;
        const long period = 10000019;
        var clock = new ManualClock();
        var limiter = new RateLimiter(new()
        {
            Limit = rate, Burst = 1, Period = TimeSpan.FromTicks(period), IdleTimeout = TimeSpan.FromDays(7)
        }, clock);
        clock.Advance(TimeSpan.FromTicks(long.MaxValue / rate - 1));
        Assert.True(limiter.TryAcquire(default).IsAllowed);
        clock.Advance(TimeSpan.FromTicks(period / rate));
        Assert.False(limiter.TryAcquire(default).IsAllowed);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(limiter.TryAcquire(default).IsAllowed);
        clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromTicks(1));
        Assert.Equal(1, limiter.ActiveKeys);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(0, limiter.ActiveKeys);
    }

    [Fact]
    public async Task ExactlyOneRecoveryProbeCanReopenOrClose()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(new() { MinimumCalls = 1 }, clock);
        await Contention.Run(_ =>
        {
            if (breaker.TryEnter(out var permit)) breaker.Complete(permit, true, default);
        }, 16);
        foreach (bool fail in new[] { true, false })
        {
            Assert.Equal(CircuitState.Open, breaker.State);
            clock.AdvanceMs(4999);
            Assert.False(breaker.TryEnter(out _));
            clock.AdvanceMs(1);
            var probes = new System.Collections.Concurrent.ConcurrentBag<CircuitPermit>();
            await Contention.Run(id =>
            {
                if (breaker.TryEnter(out var permit)) probes.Add(permit);
            }, 32);
            Assert.Equal(CircuitState.HalfOpen, breaker.State);
            breaker.Complete(Assert.Single(probes), fail, default);
        }
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public Task OpenRejectionAllocatesNothing() =>
        Task.Factory.StartNew(MeasureOpenRejection, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void MeasureOpenRejection()
    {
        var breaker = new CircuitBreaker(new() { MinimumCalls = 1 }, new ManualClock());
        Assert.True(breaker.TryEnter(out var permit));
        breaker.Complete(permit, true, default);
        for (int i = 0; i < 10000; i++) breaker.TryEnter(out _);
        int admitted = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100000; i++)
            if (breaker.TryEnter(out _)) admitted++;
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, admitted);
        Assert.Equal(0, delta);
    }
}
