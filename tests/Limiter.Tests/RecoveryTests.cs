using System.Net;
using Limiter.Core;
using Limiter.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Limiter.Tests;

public sealed class RecoveryTests
{
    private static readonly CircuitOptions FastRecovery = new()
    {
        MinimumCalls = 1,
        OpenDuration = TimeSpan.FromMilliseconds(1)
    };

    [Fact]
    public void StaleClosedAndProbeCompletionsAreIgnoredAfterTagRollover()
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(FastRecovery with { ProbeCount = 2 }, clock);
        Assert.True(breaker.TryEnter(out var oldClosed));
        Trip(breaker);
        clock.AdvanceMs(1);
        Assert.True(breaker.TryEnter(out var oldProbe));
        Trip(breaker);

        for (int generation = 2; generation <= 65_536; generation++)
        {
            clock.AdvanceMs(1);
            Assert.True(breaker.TryEnter(out var a));
            Assert.True(breaker.TryEnter(out var b));
            breaker.Complete(a, false, TimeSpan.Zero);
            breaker.Complete(b, false, TimeSpan.Zero);
            if (generation < 65_536) Trip(breaker);
        }
        Assert.Equal(CircuitState.Closed, breaker.State);
        breaker.Complete(oldClosed, true, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);

        Trip(breaker);
        clock.AdvanceMs(1);
        Assert.True(breaker.TryEnter(out var current));
        breaker.Complete(oldProbe, true, TimeSpan.Zero);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        breaker.Complete(current, false, TimeSpan.Zero);
        Assert.True(breaker.TryEnter(out var final));
        breaker.Complete(final, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void CompletionClockFaultReleasesTheOnlyProbe()
    {
        var clock = new FaultClock();
        var breaker = new CircuitBreaker(FastRecovery, clock);
        var gate = Gate(breaker);
        Trip(breaker);
        clock.Advance();
        var probe = gate.Enter(default);
        Assert.True(probe.Admitted);
        clock.FailAfter(1);
        gate.Complete(probe, true, TimeSpan.Zero);
        var retry = gate.Enter(default);
        Assert.True(retry.Admitted);
        Assert.False(gate.Enter(default).Admitted);
        gate.Complete(retry, false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
        Assert.Equal(1, gate.Snapshot().InternalErrors);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task TtfbFaultPreservesTransportResultAndDoesNotStrandAProbe(int faultAt, bool abort)
    {
        var clock = new ManualClock();
        var breaker = new CircuitBreaker(FastRecovery, clock);
        var gate = Gate(breaker);
        Trip(breaker);
        clock.AdvanceMs(1);
        int calls = 0;
        var timing = new FaultClock();
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            if (Interlocked.Increment(ref calls) == 1 && abort) ctx.Abort();
            else await ctx.Response.WriteAsync("ok");
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url, gate: gate, clock: timing);
        using var client = proxy.Client();
        timing.FailAfter(faultAt);
        using var response = await client.PostAsync("/api/forms", null);
        Assert.Equal(abort ? HttpStatusCode.BadGateway : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, calls);
        Assert.Equal(1, gate.Snapshot().InternalErrors);
        clock.AdvanceMs(1);
        Assert.Equal("ok", await client.GetStringAsync("/api/forms"));
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("invalid", 1)]
    [InlineData("24", 24)]
    [InlineData("0", 0)]
    [InlineData("Wed, 21 Oct 2015 07:28:30 GMT", 30)]
    public async Task UpstreamRejectionsReturnRetryAfterSeconds(string? delay, int expected)
    {
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.Date = "Wed, 21 Oct 2015 07:28:00 GMT";
            if (delay != null) ctx.Response.Headers.RetryAfter = delay;
            await ctx.Response.WriteAsync("slow down");
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url);
        using var client = proxy.Client();
        using var response = await client.GetAsync("/api/chat");
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(expected), response.Headers.RetryAfter?.Delta);
        Assert.Equal("slow down", await response.Content.ReadAsStringAsync());
    }

    private static TrafficGate Gate(CircuitBreaker breaker) =>
        new(new RateLimiter(new()), breaker, 10, true, NullLogger.Instance);

    private static void Trip(CircuitBreaker breaker)
    {
        Assert.True(breaker.TryEnter(out var trigger));
        breaker.Complete(trigger, true, TimeSpan.Zero);
        Assert.Equal(CircuitState.Open, breaker.State);
    }

    private sealed class FaultClock : TimeProvider
    {
        private int _remaining;
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Decrement(ref _remaining) == 0
            ? throw new InvalidOperationException("test clock fault")
            : Volatile.Read(ref _now);
        public void Advance() => Interlocked.Increment(ref _now);
        public void FailAfter(int reads) => Volatile.Write(ref _remaining, reads);
    }
}
