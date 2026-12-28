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

    [Theory]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678", 128, "2001:db8:1234:5678:9abc:def0:1234:5678")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678", 127, "2001:db8:1234:5678:9abc:def0:1234:5678")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5679", 127, "2001:db8:1234:5678:9abc:def0:1234:5678")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678", 65, "2001:db8:1234:5678:8000::")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678", 64, "2001:db8:1234:5678::")]
    [InlineData("2001:db8:1234:5679:9abc:def0:1234:5678", 63, "2001:db8:1234:5678::")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678", 56, "2001:db8:1234:5600::")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678", 48, "2001:db8:1234::")]
    [InlineData("ffff:db8:1234:5678:9abc:def0:1234:5678", 1, "8000::")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678", 0, "::")]
    public void Ipv6PrefixMaskingCoversBoundaries(string input, int prefix, string expected)
    {
        var masked = ClientKey.FromAddress(IPAddress.Parse(input), prefix);
        Assert.Equal(ClientKey.FromAddress(IPAddress.Parse(expected)), masked);
    }

    [Fact]
    public void Ipv6PrefixMaskingPreservesIpv4AndIpv4MappedAndValidatesArguments()
    {
        var ipv4 = IPAddress.Parse("1.2.3.4");
        var mapped = IPAddress.Parse("::ffff:1.2.3.4");
        foreach (int prefix in new[] { 0, 48, 56, 64, 128 })
        {
            Assert.Equal(ClientKey.FromAddress(ipv4), ClientKey.FromAddress(ipv4, prefix));
            Assert.Equal(ClientKey.FromAddress(ipv4), ClientKey.FromAddress(mapped, prefix));
        }

        Assert.Equal(
            ClientKey.FromAddress(IPAddress.Parse("fe80::"), 64),
            ClientKey.FromAddress(IPAddress.Parse("fe80::1%4"), 64));

        Assert.Throws<ArgumentNullException>(() => ClientKey.FromAddress(null!, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientKey.FromAddress(ipv4, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientKey.FromAddress(ipv4, 129));
    }

    [Fact]
    public void RotatingIpv6HostBitsInsideMaskedSlash64CannotBypassLimitOrEvictOtherClients()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(new()
        {
            Limit = 2,
            Period = TimeSpan.FromMinutes(1),
            ShardCount = 4,
            MaxKeysPerShard = 2
        }, clock);

        // Place one bystander in each of the 4 shards (1 slot free per shard).
        var bystanders = new ClientKey[4];
        int filled = 0;
        for (uint ip = 0xc633_6401u; filled < 4; ip++)
        {
            var candidate = ClientKey.FromIPv4(ip);
            int shard = (int)((uint)candidate.GetHashCode() & 3u);
            if (bystanders[shard] != default) continue;
            bystanders[shard] = candidate;
            filled++;
            Assert.True(limiter.TryAcquire(candidate).IsAllowed);
            Assert.True(limiter.TryAcquire(candidate).IsAllowed);
            Assert.False(limiter.TryAcquire(candidate).IsAllowed);
        }

        int admitted = 0;
        byte[] addrBytes = IPAddress.Parse("2001:db8:1:2::").GetAddressBytes();
        for (int i = 1; i <= 500; i++)
        {
            addrBytes[14] = (byte)(i >> 8);
            addrBytes[15] = (byte)i;
            var key = ClientKey.FromAddress(new IPAddress(addrBytes), 64);
            if (limiter.TryAcquire(key).IsAllowed) admitted++;
        }

        Assert.Equal(2, admitted);
        Assert.Equal(5, limiter.ResidentKeys);
        foreach (var bystander in bystanders)
            Assert.False(limiter.TryAcquire(bystander).IsAllowed);
    }

    [Fact]
    public Task MaskedFromAddressAllocatesZeroBytes() =>
        AllocationMeasurement.Run(() =>
        {
            var ipv6 = IPAddress.Parse("2001:db8:1:2:3:4:5:6");
            var mapped = IPAddress.Parse("::ffff:192.0.2.1");
            var ipv4 = IPAddress.Parse("192.0.2.1");
            for (int i = 0; i < 1_000; i++)
            {
                _ = ClientKey.FromAddress(ipv6, 64);
                _ = ClientKey.FromAddress(mapped, 64);
                _ = ClientKey.FromAddress(ipv4, 64);
            }
            ulong acc = 0;
            long before = AllocationMeasurement.Start();
            for (int i = 0; i < 50_000; i++)
            {
                acc = unchecked(acc + ClientKey.FromAddress(ipv6, 64).High
                    + ClientKey.FromAddress(mapped, 64).Low
                    + ClientKey.FromAddress(ipv4, 64).Low);
            }
            long delta = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.NotEqual(0UL, acc);
            Assert.Equal(0, delta);
        });

    [Fact]
    public void InvalidSettingsAreRejectedBeforeAllocatingTheStore()
    {
        foreach (var invalid in new[]
        {
            Small with { ShardCount = 3 }, Small with { MaxKeysPerShard = 0 },
            Small with { Limit = 0 }, Small with { Burst = -1 }, Small with { Limit = 65_536 },
            Small with { Period = TimeSpan.Zero }, Small with { IdleTimeout = TimeSpan.Zero },
            Small with { Algorithm = (RateAlgorithm)1234 }, Small with { MaxKeysPerShard = int.MaxValue },
            Small with { Algorithm = RateAlgorithm.TokenBucket, Limit = 65521, IdleTimeout = TimeSpan.FromDays(7) },
            Small with { Algorithm = RateAlgorithm.SlidingWindow, Limit = 10, Burst = 50 }
        })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => invalid.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimiter(invalid));
        }
    }

    [Theory]
    [InlineData(60_001, 1_000)]
    [InlineData(65_521, 1_000)]
    [InlineData(65_535, 1)]
    [InlineData(65_533, 86_400_000)]
    public void TokenBucketValidateEnforcesExact48BitIdleTimeoutBound(int limit, int periodMs)
    {
        long periodTicks = periodMs * TimeSpan.TicksPerMillisecond;
        long a = periodTicks, b = limit;
        while (b != 0) (a, b) = (b, a % b);
        long scale = limit / a;
        long cost = periodTicks / a;
        long maxTicks = Math.Min(TimeSpan.FromDays(7).Ticks, (((1L << 48) - 1) - cost) / scale);

        var valid = Small with
        {
            Algorithm = RateAlgorithm.TokenBucket,
            Limit = limit,
            Period = TimeSpan.FromTicks(periodTicks),
            IdleTimeout = TimeSpan.FromTicks(maxTicks)
        };
        valid.Validate();
        _ = new RateLimiter(valid, new ManualClock());

        var invalid = valid with { IdleTimeout = TimeSpan.FromTicks(maxTicks + 1) };
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => invalid.Validate());
        Assert.Equal(nameof(RateLimitOptions.IdleTimeout), ex.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimiter(invalid, new ManualClock()));
    }

    [Fact]
    public void TokenBucketAllowsSevenDayIdleTimeoutWhenGcdReducesScale()
    {
        // Limit=10_000 divides Period=1s (10_000_000 ticks), so scale=1 and 7 days fits comfortably.
        var options = Small with
        {
            Algorithm = RateAlgorithm.TokenBucket,
            Limit = 10_000,
            Period = TimeSpan.FromSeconds(1),
            IdleTimeout = TimeSpan.FromDays(7)
        };
        options.Validate();
        _ = new RateLimiter(options, new ManualClock());
    }

    [Fact]
    public void SlidingWindowRejectsUnsupportedBurstOverridesInValidate()
    {
        var defaultBurst = Small with { Algorithm = RateAlgorithm.SlidingWindow, Limit = 10, Burst = 0 };
        var matchingBurst = Small with { Algorithm = RateAlgorithm.SlidingWindow, Limit = 10, Burst = 10 };
        defaultBurst.Validate();
        matchingBurst.Validate();
        _ = new RateLimiter(defaultBurst, new ManualClock());
        _ = new RateLimiter(matchingBurst, new ManualClock());

        foreach (int badBurst in new[] { 1, 9, 11, 50 })
        {
            var invalid = Small with { Algorithm = RateAlgorithm.SlidingWindow, Limit = 10, Burst = badBurst };
            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => invalid.Validate());
            Assert.Equal(nameof(RateLimitOptions.Burst), ex.ParamName);
            Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimiter(invalid, new ManualClock()));
        }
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
            long before = AllocationMeasurement.Start();
            for (uint i = 0; i < 1_000_000; i++) limiter.TryAcquire(ClientKey.FromIPv4(i * 2654435761u));
            long delta = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, delta);
            Assert.Equal(256, limiter.ResidentKeys);
        });
}
