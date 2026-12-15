using Limiter.Core;

namespace Limiter.Tests;

public sealed class BoundaryTests
{
    private static readonly ClientKey Key = new(42, 17);

    [Theory]
    [InlineData(RateAlgorithm.Gcra, 63)]
    [InlineData(RateAlgorithm.TokenBucket, 48)]
    [InlineData(RateAlgorithm.TokenBucket, 63)]
    public void JitterMatchesAnIndependentCreditModelAcrossClockWrap(RateAlgorithm algorithm, int bits)
    {
        const int rate = 65_521;
        const int capacity = 7;
        const long cost = TimeSpan.TicksPerSecond;
        var clock = new ManualClock();
        var limiter = new RateLimiter(new()
        {
            Algorithm = algorithm,
            Limit = rate,
            Burst = capacity,
            ShardCount = 1,
            MaxKeysPerShard = 1
        }, clock);
        long boundary = (long)((1UL << bits) / rate);
        clock.Advance(TimeSpan.FromTicks(boundary - 1000));
        long credit = capacity * cost;
        var random = new Random(617);
        for (int i = 0; i < 50_000; i++)
        {
            int advance = random.Next(0, 300);
            clock.Advance(TimeSpan.FromTicks(advance));
            credit = Math.Min(capacity * cost, credit + (long)advance * rate);
            bool allowed = credit >= cost;
            if (allowed) credit -= cost;
            var decision = limiter.TryAcquire(Key);
            Assert.Equal(allowed, decision.IsAllowed);
            Assert.Equal(credit / cost, decision.Remaining);
            Assert.Equal(allowed ? 0 : 1, decision.RetryAfterMs);
            Assert.Equal(1, decision.ResetAfterMs);
        }
    }

    [Fact]
    public void WindowNumberWrapRetainsThePreviousWindow()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(new()
        {
            Algorithm = RateAlgorithm.SlidingWindow,
            Limit = 2,
            Period = TimeSpan.FromMilliseconds(1)
        }, clock);
        clock.Advance(TimeSpan.FromTicks((long)uint.MaxValue * TimeSpan.TicksPerMillisecond));
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        clock.AdvanceMs(1);
        Assert.False(limiter.TryAcquire(Key).IsAllowed);
        clock.Advance(TimeSpan.FromTicks(5000));
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        Assert.False(limiter.TryAcquire(Key).IsAllowed);
    }

    [Theory]
    [InlineData(RateAlgorithm.Gcra)]
    [InlineData(RateAlgorithm.TokenBucket)]
    [InlineData(RateAlgorithm.SlidingWindow)]
    public void SuccessfulAndRejectedResidentCallsAllocateZeroBytes(RateAlgorithm algorithm)
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(new() { Algorithm = algorithm, Limit = 1 }, clock);
        int allowed = 0;
        for (int i = 0; i < 10_000; i++)
        {
            clock.AdvanceMs(2000);
            limiter.TryAcquire(Key);
            limiter.TryAcquire(Key);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100_000; i++)
        {
            clock.AdvanceMs(2000);
            if (limiter.TryAcquire(Key).IsAllowed) allowed++;
            if (limiter.TryAcquire(Key).IsAllowed) allowed++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(100_000, allowed);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task AThrowingClockDoesNotLeaveARecycledSlotPinned()
    {
        var clock = new ThrowOnceClock();
        var limiter = new RateLimiter(new() { ShardCount = 1, MaxKeysPerShard = 1 }, clock);
        Assert.True(limiter.TryAcquire(Key).IsAllowed);
        clock.ThrowNext = true;
        Assert.Throws<InvalidOperationException>(() => limiter.TryAcquire(Key));
        var replacement = await Task.Run(() => limiter.TryAcquire(new(0, 1))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(replacement.IsAllowed);
        Assert.Equal(1, limiter.ResidentKeys);
    }

    private sealed class ThrowOnceClock : TimeProvider
    {
        public bool ThrowNext { get; set; }
        public override long GetTimestamp()
        {
            if (!ThrowNext) return 0;
            ThrowNext = false;
            throw new InvalidOperationException("test failure");
        }
    }
}
