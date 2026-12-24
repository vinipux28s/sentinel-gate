using System.Net;
using Limiter.Core;

namespace Limiter.Tests;

public sealed class RateLimiterTests
{
    private static readonly ClientKey Key = ClientKey.FromIPv4(1);
    private static readonly RateLimitOptions Small = new() { ShardCount = 1, MaxKeysPerShard = 4 };

    [Theory]
    [InlineData(RateAlgorithm.Gcra)]
    [InlineData(RateAlgorithm.TokenBucket)]
    public void BurstIsExactAndIdleTimeCannotStockpileExtraTokens(RateAlgorithm algorithm)
    {
        var clock = new ManualClock(long.MaxValue - 1_000_000);
        var limiter = new RateLimiter(Small with { Algorithm = algorithm, Limit = 4, Burst = 3 }, clock);
        Assert.Equal(new(true, 3, 2, 0, 250), limiter.TryAcquire(Key));
        Assert.Equal(new(true, 3, 1, 0, 500), limiter.TryAcquire(Key));
        Assert.Equal(new(true, 3, 0, 0, 750), limiter.TryAcquire(Key));
        Assert.Equal(new(false, 3, 0, 250, 750), limiter.TryAcquire(Key));
        clock.AdvanceMs(249);
        Assert.Equal(new(false, 3, 0, 1, 501), limiter.TryAcquire(Key));
        clock.AdvanceMs(1);
        Assert.Equal(new(true, 3, 0, 0, 750), limiter.TryAcquire(Key));
        clock.AdvanceMs(5_000);
        for (int i = 0; i < 3; i++) Assert.True(limiter.TryAcquire(Key).IsAllowed);
        Assert.False(limiter.TryAcquire(Key).IsAllowed);
    }

    [Theory]
    [InlineData(RateAlgorithm.Gcra)]
    [InlineData(RateAlgorithm.TokenBucket)]
    public void FractionalIntervalsCarryWithoutDrift(RateAlgorithm algorithm)
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(Small with { Algorithm = algorithm, Limit = 3, Burst = 2 }, clock);
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        Assert.Equal(334, limiter.TryAcquire(Key).RetryAfterMs);
        clock.Advance(TimeSpan.FromTicks(3_333_333));
        Assert.False(limiter.TryAcquire(Key).IsAllowed);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        clock.Advance(TimeSpan.FromTicks(3_333_333));
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        clock.Advance(TimeSpan.FromTicks(3_333_333));
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        Assert.Equal(334, limiter.TryAcquire(Key).RetryAfterMs);
    }

    [Fact]
    public void WeightedWindowRejectsBlindBoundaryBursts()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(Small with { Algorithm = RateAlgorithm.SlidingWindow, Limit = 4 }, clock);
        clock.AdvanceMs(900);
        for (int i = 0; i < 4; i++) Assert.Equal(new(true, 4, 3 - i, 0, 1100), limiter.TryAcquire(Key));
        Assert.Equal(new(false, 4, 0, 350, 1100), limiter.TryAcquire(Key));
        clock.AdvanceMs(100);
        Assert.Equal(new(false, 4, 0, 250, 1000), limiter.TryAcquire(Key));
        clock.AdvanceMs(249);
        Assert.Equal(1, limiter.TryAcquire(Key).RetryAfterMs);
        clock.AdvanceMs(1);
        Assert.Equal(new(true, 4, 0, 0, 1750), limiter.TryAcquire(Key));
        Assert.Equal(250, limiter.TryAcquire(Key).RetryAfterMs);
        clock.AdvanceMs(2_000);
        Assert.Equal(new(true, 4, 3, 0, 1750), limiter.TryAcquire(Key));
    }

    [Theory]
    [InlineData(RateAlgorithm.Gcra)]
    [InlineData(RateAlgorithm.TokenBucket)]
    [InlineData(RateAlgorithm.SlidingWindow)]
    public void IdleTimeoutAndPressureEvictExpiredKeysFirst(RateAlgorithm algorithm)
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(Small with
        {
            Algorithm = algorithm,
            Limit = 1,
            MaxKeysPerShard = 2,
            IdleTimeout = TimeSpan.FromMilliseconds(50)
        }, clock);
        ClientKey other = ClientKey.FromIPv4(2);
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        Assert.True(limiter.TryAcquire(other).IsAllowed);
        clock.AdvanceMs(40);
        Assert.False(limiter.TryAcquire(Key).IsAllowed);
        clock.AdvanceMs(10);
        Assert.Equal(1, limiter.ActiveKeys);
        Assert.True(limiter.TryAcquire(ClientKey.FromIPv4(3)).IsAllowed);
        Assert.False(limiter.TryAcquire(Key).IsAllowed);
        Assert.Equal(2, limiter.ResidentKeys);
        clock.AdvanceMs(50);
        Assert.Equal(0, limiter.ActiveKeys);
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
    }

    [Fact]
    public void ClockGivesReusedKeysASecondChance()
    {
        var limiter = new RateLimiter(Small with { Limit = 1, MaxKeysPerShard = 3 }, new ManualClock());
        bool Acquire(uint n) => limiter.TryAcquire(ClientKey.FromIPv4(n)).IsAllowed;
        for (uint n = 1; n <= 4; n++) Assert.True(Acquire(n));
        Assert.False(Acquire(2)); // second chance for #2 at the next sweep
        Assert.True(Acquire(5));
        Assert.False(Acquire(2));
        Assert.True(Acquire(3));
        Assert.Equal(3, limiter.ResidentKeys);
    }

    [Fact]
    public void MappedAddressesShareOneIdentityAndHashCollisionsNeverAlias()
    {
        var ipv4 = IPAddress.Parse("192.0.2.1");
        Assert.Equal(ClientKey.FromIPv4(0xc0000201), ClientKey.FromAddress(ipv4));
        Assert.Equal(ClientKey.FromAddress(ipv4), ClientKey.FromAddress(ipv4.MapToIPv6()));
        Assert.NotEqual(ClientKey.FromAddress(ipv4), ClientKey.FromAddress(IPAddress.Parse("::c000:201")));

        var a = new ClientKey(1, 2);
        var b = new ClientKey(1UL << 32, 2);
        var limiter = new RateLimiter(Small with { Limit = 1 }, new ManualClock());
        Assert.True(limiter.TryAcquire(a).IsAllowed);
        Assert.True(limiter.TryAcquire(b).IsAllowed);
        Assert.False(limiter.TryAcquire(a).IsAllowed);
        Assert.False(limiter.TryAcquire(b).IsAllowed);
    }

    [Fact]
    public void InvalidSettingsAreRejectedBeforeAllocatingTheStore()
    {
        foreach (var invalid in new[]
        {
            Small with { ShardCount = 3 }, Small with { MaxKeysPerShard = 0 },
            Small with { Limit = 0 }, Small with { Burst = -1 }, Small with { Limit = 65_536 },
            Small with { Period = TimeSpan.Zero }, Small with { IdleTimeout = TimeSpan.Zero },
            Small with { Algorithm = (RateAlgorithm)1234 }, Small with { MaxKeysPerShard = int.MaxValue },
            Small with { Algorithm = RateAlgorithm.TokenBucket, Limit = 65521, IdleTimeout = TimeSpan.FromDays(7) }
        })
            Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimiter(invalid));
    }

    [Theory]
    [InlineData(RateAlgorithm.Gcra)]
    [InlineData(RateAlgorithm.TokenBucket)]
    [InlineData(RateAlgorithm.SlidingWindow)]
    public Task UniqueIpChurnAllocatesNoManagedMemoryAfterWarmup(RateAlgorithm algorithm) =>
        AllocationMeasurement.Run(() =>
        {
            var limiter = new RateLimiter(Small with { Algorithm = algorithm, ShardCount = 8, MaxKeysPerShard = 32 });
            for (uint i = 0; i < 10_000; i++) limiter.TryAcquire(ClientKey.FromIPv4(i));
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (uint i = 0; i < 1_000_000; i++) limiter.TryAcquire(ClientKey.FromIPv4(i * 2654435761u));
            long delta = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, delta);
            Assert.Equal(256, limiter.ResidentKeys);
        });
}
