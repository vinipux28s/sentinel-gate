using System.Net;
using System.Net.Http.Json;
using Limiter.Core;
using Limiter.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Limiter.Tests;

public sealed class TransportTests
{
    [Fact]
    public async Task CancellingARecoveryProbeFreesThePermitAndCancelsTheOrigin()
    {
        var clock = new ManualClock();
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var origin = await TestServer.Upstream(async ctx =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    ctx.Response.StatusCode = 500;
                    return;
                case 2:
                    using (ctx.RequestAborted.Register(() => aborted.TrySetResult()))
                    {
                        started.SetResult();
                        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return;
                default:
                    await ctx.Response.WriteAsync("recovered");
                    return;
            }
        });
        await using var proxy = await TestServer.Sidecar(origin.Url, ["--Proxy:Circuit:MinimumCalls=1"], clock: clock);
        using var client = proxy.Client();
        using var first = await client.GetAsync("/chat");
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        clock.AdvanceMs(5000);
        using var cancel = new CancellationTokenSource();
        var probe = client.GetAsync("/chat", cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("recovered", await client.GetStringAsync("/chat"));
        var stats = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal("Closed", stats.CircuitState);
        Assert.Equal(1, stats.Failed);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task IdleTimeoutAbortsAPartialBodyWithoutAppendingAnErrorOrCountingASlowFirstByte()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var origin = await TestServer.Upstream(async ctx =>
        {
            using var registration = ctx.RequestAborted.Register(() => cancelled.TrySetResult());
            await ctx.Response.WriteAsync("first");
            await ctx.Response.Body.FlushAsync();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        await using var proxy = await TestServer.Sidecar(origin.Url,
            ["--Proxy:Circuit:MinimumCalls=1", "--Proxy:StreamIdleTimeout=00:00:00.250"]);
        using var client = proxy.Client();
        using var response = await client.GetAsync("/", HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStreamAsync();
        byte[] prefix = new byte[5];
        await body.ReadExactlyAsync(prefix);
        Assert.Equal("first"u8.ToArray(), prefix);
        await Assert.ThrowsAnyAsync<IOException>(async () =>
            await body.ReadAsync(prefix).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var stats = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal(1, stats.StreamErrors);
        Assert.Equal(0, stats.Failed);
        Assert.Equal("Closed", stats.CircuitState);
    }

    [Fact]
    public async Task HeadAndNoContentPreserveBodylessResponses()
    {
        await using var origin = await TestServer.Upstream(ctx =>
        {
            if (ctx.Request.Method == "HEAD") ctx.Response.ContentLength = 1234;
            else ctx.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        await using var proxy = await TestServer.Sidecar(origin.Url);
        using var client = proxy.Client();
        using var head = await client.SendAsync(new(HttpMethod.Head, "/files"));
        Assert.Equal(1234, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        using var none = await client.GetAsync("/empty");
        Assert.Equal(HttpStatusCode.NoContent, none.StatusCode);
        Assert.Empty(await none.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BreakerExceptionsCannotReplayOrReplaceAnUpstreamResponse(bool onEntry)
    {
        int calls = 0;
        await using var origin = await TestServer.Upstream(ctx =>
        {
            Interlocked.Increment(ref calls);
            return ctx.Response.WriteAsync("forwarded");
        });
        var breaker = new FaultyBreaker(onEntry);
        var gate = new TrafficGate(new RateLimiter(new()), breaker, 10, true, NullLogger.Instance);
        await using var proxy = await TestServer.Sidecar(origin.Url, gate: gate);
        using var client = proxy.Client();
        Assert.Equal("forwarded", await client.GetStringAsync("/forms"));
        Assert.Equal(1, calls);
        Assert.Equal(1, gate.Snapshot().InternalErrors);
        Assert.Equal(onEntry ? 0 : 1, breaker.Abandoned);
    }

    [Theory]
    [InlineData("file:///tmp")]
    [InlineData("http://example.test/other")]
    [InlineData("https://example.test?route=elsewhere")]
    public void UpstreamMustBeASingleFixedOrigin(string origin) =>
        Assert.Throws<ArgumentException>(() => new Sidecar(new() { Upstream = origin },
            TimeProvider.System, NullLogger<Sidecar>.Instance));

    private sealed class FaultyBreaker(bool onEntry) : ICircuitBreaker
    {
        public CircuitState State => CircuitState.Closed;
        public bool TryEnter(out CircuitPermit permit)
        {
            if (onEntry) throw new InvalidOperationException("entry failure");
            permit = default;
            return true;
        }

        public void Complete(CircuitPermit permit, bool failed, TimeSpan timeToFirstByte)
        {
            if (!onEntry) throw new InvalidOperationException("outcome failure");
        }

        public int Abandoned { get; private set; }
        public void Abandon(CircuitPermit permit) => Abandoned++;
    }
}
