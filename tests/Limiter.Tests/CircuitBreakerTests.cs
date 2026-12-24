using Limiter.Core;

namespace Limiter.Tests;

public sealed class CircuitBreakerTests
{
    private static readonly CircuitOptions Policy = new()
    {
        WindowSize = 4,
        MinimumCalls = 4,
        SlowThreshold = TimeSpan.FromMilliseconds(100),
        OpenDuration = TimeSpan.FromSeconds(1)
    };

    private static CircuitPermit Enter(CircuitBreaker breaker)
    {
        Assert.True(breaker.TryEnter(out var permit));
        return permit;
    }

    private static void Call(CircuitBreaker breaker, bool failure = false, int ttfb = 10) =>
        breaker.Complete(Enter(breaker), failure, TimeSpan.FromMilliseconds(ttfb));

    [Fact]
    public void RingOverwritesTheOldestErrorBeforeCounting()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy, clock);
        Call(breaker, true);
        for (int i = 0; i < 3; i++) Call(breaker);
        Call(breaker, true);
        Assert.Equal(CircuitState.Closed, breaker.State);
        Call(breaker, true);
        Assert.Equal(CircuitState.Open, breaker.State);
        clock.AdvanceMs(999);
        Assert.False(breaker.TryEnter(out _));
        clock.AdvanceMs(1);
        var probe = Enter(breaker);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        breaker.Complete(probe, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
        for (int i = 0; i < 3; i++) Call(breaker, true);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void SlowResponsesTripIndependentlyAndFailedOrSlowProbesRestartTheTimeout()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy, clock);
        Call(breaker, ttfb: 100);
        Call(breaker, ttfb: 150);
        Call(breaker, ttfb: 99);
        Assert.Equal(CircuitState.Closed, breaker.State);
        Call(breaker);
        Assert.Equal(CircuitState.Open, breaker.State);
        clock.AdvanceMs(1000);
        Call(breaker, ttfb: 101);
        Assert.False(breaker.TryEnter(out _));
        clock.AdvanceMs(1000);
        Call(breaker, true);
        Assert.Equal(CircuitState.Open, breaker.State);
        clock.AdvanceMs(1000);
        Call(breaker);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(20)]
    public async Task OnlyConfiguredProbesEnterUnderAConcurrentHerd(int probes)
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy with { MinimumCalls = 1, ProbeCount = probes }, clock);
        var stale = Enter(breaker);
        Call(breaker, true);
        clock.AdvanceMs(1000);
        int allowed = 0;
        var permits = new CircuitPermit[probes];
        await Contention.Run(_ =>
        {
            for (int i = 0; i < 1024; i++)
                if (breaker.TryEnter(out var permit))
                    permits[Interlocked.Increment(ref allowed) - 1] = permit;
        });
        Assert.Equal(probes, allowed);
        foreach (var permit in permits)
        {
            Assert.Equal(CircuitState.HalfOpen, breaker.State);
            Assert.False(breaker.TryEnter(out _));
            breaker.Complete(permit, false, TimeSpan.Zero);
        }
        breaker.Complete(stale, true, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void AbandonedProbesAreReplacedAndOldProbeResultsCannotCloseANewCycle()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy with { ProbeCount = 2, MinimumCalls = 1 }, clock);
        Call(breaker, true);
        clock.AdvanceMs(1000);
        var old = Enter(breaker);
        var cancelled = Enter(breaker);
        Assert.False(breaker.TryEnter(out _));
        breaker.Abandon(cancelled);
        Call(breaker, true);
        clock.AdvanceMs(1000);
        var current = Enter(breaker);
        Call(breaker);
        breaker.Complete(old, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        breaker.Complete(current, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public Task SteadyStateDecisionAndOutcomeAreAllocationFree() =>
        AllocationMeasurement.Run(() =>
        {
            var breaker = new CircuitBreaker(Policy);
            for (int i = 0; i < 10_000; i++) Call(breaker);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100_000; i++)
            {
                breaker.TryEnter(out var permit);
                breaker.Complete(permit, false, TimeSpan.Zero);
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, bytes);
        });

    [Fact]
    public void InvalidPoliciesAreRejected()
    {
        foreach (var invalid in new[]
        {
            Policy with { MinimumCalls = 5 }, Policy with { WindowSize = 21 }, Policy with { ErrorPercent = 0 },
            Policy with { ProbeCount = 0 }, Policy with { SlowThreshold = TimeSpan.Zero },
            Policy with { OpenDuration = TimeSpan.Zero }, Policy with { SlowPercent = 101 }
        })
            Assert.Throws<ArgumentOutOfRangeException>(() => new CircuitBreaker(invalid));
    }
}
