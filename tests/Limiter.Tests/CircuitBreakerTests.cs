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
            long before = AllocationMeasurement.Start();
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
            Policy with { OpenDuration = TimeSpan.Zero }, Policy with { SlowPercent = 101 },
            Policy with { ProbeTimeout = TimeSpan.Zero },
            Policy with { ProbeTimeout = TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - 1) },
            Policy with { ProbeTimeout = TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) },
            Policy with { ProbeTimeout = TimeSpan.FromSeconds(-1) }
        })
            Assert.Throws<ArgumentOutOfRangeException>(() => new CircuitBreaker(invalid));
    }

    [Fact]
    public void StateReportsHalfOpenOnceOpenDurationElapsesWithoutMutatingState()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy with { MinimumCalls = 1, OpenDuration = TimeSpan.FromSeconds(2) }, clock);
        Call(breaker, true);
        Assert.Equal(CircuitState.Open, breaker.State);
        clock.AdvanceMs(1999);
        Assert.Equal(CircuitState.Open, breaker.State);
        clock.AdvanceMs(1);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        var probe = Enter(breaker);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        Assert.False(breaker.TryEnter(out _));
        breaker.Complete(probe, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void LeakedHalfOpenProbeExpiresAndLateCompletionOrAbandonCannotCorruptReplacement()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy with
        {
            MinimumCalls = 1,
            ProbeCount = 2,
            OpenDuration = TimeSpan.FromSeconds(1),
            ProbeTimeout = TimeSpan.FromMilliseconds(500)
        }, clock);
        Call(breaker, true);
        clock.AdvanceMs(1000);

        var leaked = Enter(breaker);
        var healthy = Enter(breaker);
        Assert.False(breaker.TryEnter(out _));
        breaker.Complete(healthy, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);

        clock.AdvanceMs(499);
        Assert.False(breaker.TryEnter(out _));

        clock.AdvanceMs(1);
        var replacement = Enter(breaker);
        Assert.False(breaker.TryEnter(out _));

        // Late completion and abandon on the expired permit must not close, reopen, or free replacement's slot.
        breaker.Complete(leaked, true, TimeSpan.Zero);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        breaker.Complete(leaked, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        breaker.Abandon(leaked);
        Assert.False(breaker.TryEnter(out _));

        breaker.Complete(replacement, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void UnreclaimedExpiredProbeIsIgnoredOnLateCompleteAndReleasesSlot()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy with
        {
            MinimumCalls = 1,
            ProbeCount = 1,
            OpenDuration = TimeSpan.FromSeconds(1),
            ProbeTimeout = TimeSpan.FromMilliseconds(200)
        }, clock);
        Call(breaker, true);
        clock.AdvanceMs(1000);

        var expired = Enter(breaker);
        clock.AdvanceMs(200);
        breaker.Complete(expired, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);

        var replacement = Enter(breaker);
        Assert.False(breaker.TryEnter(out _));
        breaker.Complete(replacement, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void InfiniteProbeTimeoutDisablesHalfOpenLeaseExpiration()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy with
        {
            MinimumCalls = 1,
            ProbeCount = 1,
            OpenDuration = TimeSpan.FromSeconds(1),
            ProbeTimeout = Timeout.InfiniteTimeSpan
        }, clock);
        Call(breaker, true);
        clock.AdvanceMs(1000);

        var held = Enter(breaker);
        clock.Advance(TimeSpan.FromDays(10));
        Assert.False(breaker.TryEnter(out _));
        breaker.Complete(held, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public async Task ConcurrentProbeTimeoutReclamationAndLateCompletionsPreserveInvariants()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(Policy with
        {
            MinimumCalls = 1,
            ProbeCount = 2,
            OpenDuration = TimeSpan.FromMilliseconds(10),
            ProbeTimeout = TimeSpan.FromMilliseconds(50)
        }, clock);

        for (int round = 0; round < 64; round++)
        {
            Call(breaker, true);
            clock.AdvanceMs(10);

            var staleA = Enter(breaker);
            var staleB = Enter(breaker);
            Assert.False(breaker.TryEnter(out _));
            clock.AdvanceMs(50);

            int reclaimed = 0;
            var replacements = new CircuitPermit[2];
            await Contention.Run(id =>
            {
                if (id == 0) breaker.Complete(staleA, true, TimeSpan.Zero);
                else if (id == 1) breaker.Abandon(staleB);
                else if (id == 2) breaker.Complete(staleA, false, TimeSpan.Zero);
                else
                {
                    for (int i = 0; i < 64; i++)
                    {
                        if (breaker.TryEnter(out var permit))
                        {
                            int slot = Interlocked.Increment(ref reclaimed) - 1;
                            if (slot < replacements.Length) replacements[slot] = permit;
                        }
                    }
                }
            }, workers: 16);

            Assert.Equal(2, reclaimed);
            Assert.Equal(CircuitState.HalfOpen, breaker.State);
            Assert.False(breaker.TryEnter(out _));
            breaker.Complete(replacements[0], false, TimeSpan.Zero);
            breaker.Complete(replacements[1], false, TimeSpan.Zero);
            Assert.Equal(CircuitState.Closed, breaker.State);
        }
    }

    [Fact]
    public Task HalfOpenProbeReclamationAndStateCheckAllocateZeroBytes() =>
        AllocationMeasurement.Run(() =>
        {
            var clock = new ManualClock();
            var breaker = new CircuitBreaker(Policy with
            {
                MinimumCalls = 1,
                ProbeCount = 1,
                OpenDuration = TimeSpan.FromMilliseconds(10),
                ProbeTimeout = TimeSpan.FromMilliseconds(20)
            }, clock);

            for (int i = 0; i < 500; i++)
            {
                Assert.True(breaker.TryEnter(out var trip));
                breaker.Complete(trip, true, TimeSpan.Zero);
                clock.AdvanceMs(10);
                _ = breaker.State;
                Assert.True(breaker.TryEnter(out var leaked));
                clock.AdvanceMs(20);
                Assert.True(breaker.TryEnter(out var replacement));
                breaker.Complete(leaked, true, TimeSpan.Zero);
                breaker.Abandon(leaked);
                breaker.Complete(replacement, false, TimeSpan.Zero);
            }

            int halfOpenStates = 0;
            int cycles = 0;
            long before = AllocationMeasurement.Start();
            for (int i = 0; i < 10_000; i++)
            {
                if (!breaker.TryEnter(out var trip)) break;
                breaker.Complete(trip, true, TimeSpan.Zero);
                clock.AdvanceMs(10);
                if (breaker.State == CircuitState.HalfOpen) halfOpenStates++;
                if (!breaker.TryEnter(out var leaked)) break;
                clock.AdvanceMs(20);
                if (!breaker.TryEnter(out var replacement)) break;
                breaker.Complete(leaked, true, TimeSpan.Zero);
                breaker.Abandon(leaked);
                breaker.Complete(replacement, false, TimeSpan.Zero);
                cycles++;
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(10_000, cycles);
            Assert.Equal(10_000, halfOpenStates);
            Assert.Equal(0, bytes);
        });
}
