using System.Net;
using System.Net.Http.Json;
using System.Text;
using Limiter.Core;
using Limiter.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Limiter.Tests;

public sealed class ProxyTests
{
    private static readonly string[] SensitiveBreaker =
    [
        "--Proxy:Circuit:MinimumCalls=1", "--Proxy:Circuit:SlowThreshold=00:00:00.500",
        "--Proxy:Circuit:OpenDuration=00:01:00"
    ];

    [Fact]
    public async Task FirstTokenArrivesBeforeUpstreamFinishesAndLongStreamIsHealthy()
    {
        var clock = new ManualClock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: first\n\n");
            await ctx.Response.Body.FlushAsync();
            await release.Task.WaitAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsync("data: last\n\n");
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url, SensitiveBreaker, clock: clock);
        using var client = proxy.Client();
        try
        {
            using var response = await client.GetAsync("/chat", HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            Assert.Equal("data: first", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            clock.AdvanceMs(15_000);
            release.SetResult();
            Assert.Contains("data: last", await reader.ReadToEndAsync());
            var metrics = await client.GetFromJsonAsync<Telemetry>("/metrics");
            Assert.Equal("Closed", metrics.CircuitState);
            Assert.Equal(0, metrics.P99);
            Assert.Equal(1, metrics.Allowed);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task EarlyHeadersDoNotHideSlowFirstBodyByte()
    {
        var clock = new ManualClock();
        int received = 0;
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            Interlocked.Increment(ref received);
            await ctx.Response.StartAsync();
            await ctx.Response.Body.FlushAsync();
            clock.AdvanceMs(1_500);
            await ctx.Response.WriteAsync("slow");
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url, SensitiveBreaker, clock: clock);
        using var client = proxy.Client();
        Assert.Equal("slow", await client.GetStringAsync("/chat"));
        using var blocked = await client.GetAsync("/chat");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        Assert.Equal("Open", Header(blocked, "X-Circuit-State"));
        AssertDecisionHeaders(blocked);
        Assert.Equal(1, received);
        var metrics = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal(1500, metrics.P50);
        Assert.Equal(1, metrics.CircuitOpen);
    }

    [Fact]
    public async Task UntrustedForwardingHeadersCannotChangeIdentityOrBypassLimits()
    {
        await using var upstream = await TestServer.Upstream(ctx => ctx.Response.WriteAsync(
            $"{ctx.Request.Headers["X-Forwarded-For"]}|{ctx.Request.Headers["Forwarded"]}|{ctx.Request.Headers["X-Real-IP"]}"));
        await using var proxy = await TestServer.Sidecar(upstream.Url,
            ["--Proxy:Rate:Limit=1", "--Proxy:Rate:Period=00:00:01.100"], clock: new ManualClock());
        using var client = proxy.Client();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1");
        client.DefaultRequestHeaders.Add("Forwarded", "for=192.0.2.1");
        client.DefaultRequestHeaders.Add("X-Real-IP", "192.0.2.1");
        using var first = await client.GetAsync("/api");
        AssertDecisionHeaders(first);
        Assert.Equal("127.0.0.1||", await first.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove("X-Forwarded-For");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.2");
        using var denial = await client.GetAsync("/api");
        Assert.Equal(HttpStatusCode.TooManyRequests, denial.StatusCode);
        AssertDecisionHeaders(denial);
        Assert.Equal("1", Header(denial, "X-RateLimit-Limit"));
        Assert.Equal("0", Header(denial, "X-RateLimit-Remaining"));
        Assert.Equal("2", Header(denial, "X-RateLimit-Reset"));
        Assert.Equal(TimeSpan.FromSeconds(2), denial.Headers.RetryAfter?.Delta);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        var metrics = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal(1, metrics.Dropped);
        Assert.Equal(1, metrics.ActiveKeys);
    }

    [Fact]
    public async Task ForwardsBodyAndQueryAndStripsConnectionSpecificHeadersBothWays()
    {
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            using var body = new StreamReader(ctx.Request.Body);
            ctx.Response.Headers.Connection = "X-Private";
            ctx.Response.Headers["X-Private"] = "private";
            ctx.Response.Headers["X-RateLimit-Limit"] = "9999";
            ctx.Response.Headers.Append("Set-Cookie", "a=1");
            ctx.Response.Headers.Append("Set-Cookie", "b=2");
            await ctx.Response.WriteAsync(string.Join('|', ctx.Request.Method, ctx.Request.Path,
                ctx.Request.QueryString, ctx.Request.Headers["X-Forwarded-For"], ctx.Request.Headers["X-Remove"],
                ctx.Request.Headers["X-Keep"], ctx.Request.ContentType, await body.ReadToEndAsync()));
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url, ["--Proxy:TrustedProxies:0=127.0.0.0/8"]);
        using var client = proxy.Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/forms?q=a%26b");
        request.Headers.Add("X-Forwarded-For", "203.0.113.1, 198.51.100.8, 127.0.0.2");
        request.Headers.Add("Connection", "X-Remove");
        request.Headers.Add("X-Remove", "not-for-upstream");
        request.Headers.Add("X-Keep", "public");
        request.Content = new StringContent("{\"a\":2}", Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("POST|/api/forms|?q=a%26b|198.51.100.8||public|application/json; charset=utf-8|{\"a\":2}",
            await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("X-Private"));
        Assert.Equal("10", Header(response, "X-RateLimit-Limit"));
        Assert.Equal(2, response.Headers.GetValues("Set-Cookie").Count());
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.ServiceUnavailable)]
    public async Task InternalFailuresRespectFailOpenAndNeverReplayRequests(bool failOpen, HttpStatusCode expected)
    {
        int calls = 0;
        await using var upstream = await TestServer.Upstream(ctx =>
        {
            Interlocked.Increment(ref calls);
            return ctx.Response.WriteAsync("ok");
        });
        var gate = new TrafficGate(new FaultyLimiter(), new CircuitBreaker(new()), 20, failOpen, NullLogger.Instance);
        await using var proxy = await TestServer.Sidecar(upstream.Url, gate: gate);
        using var client = proxy.Client();
        using var response = await client.GetAsync("/forms");
        Assert.Equal(expected, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Circuit-State"));
        AssertDecisionHeaders(response);
        Assert.Equal(failOpen ? 1 : 0, calls);
        Assert.Equal(1, gate.Snapshot().InternalErrors);
    }

    [Fact]
    public async Task TimeoutCancelsUpstreamAndCountsAsFailureWithoutLosingRateHeaders()
    {
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            using var registration = ctx.RequestAborted.Register(() => aborted.TrySetResult());
            await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url,
            [.. SensitiveBreaker, "--Proxy:FirstByteTimeout=00:00:00.300"]);
        using var client = proxy.Client();
        using var response = await client.GetAsync("/slow");
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        AssertDecisionHeaders(response);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Open", (await client.GetFromJsonAsync<Telemetry>("/metrics")).CircuitState);
    }

    [Fact]
    public async Task UpstreamRedirectsAndCookiesStayWithTheirOriginalClient()
    {
        await using var upstream = await TestServer.Upstream(ctx =>
        {
            if (ctx.Request.Path == "/first")
            {
                ctx.Response.Headers.SetCookie = "name=value";
                ctx.Response.Redirect("/second");
                return Task.CompletedTask;
            }
            return ctx.Response.WriteAsync(ctx.Request.Headers.Cookie.ToString());
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url);
        using var first = proxy.Client();
        using var second = proxy.Client();
        using var response = await first.GetAsync("/first");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/second", response.Headers.Location?.OriginalString);
        Assert.Equal("", await second.GetStringAsync("/second"));
    }

    [Fact]
    public async Task SidecarMasksIpv6ClientKeysWhenIpv6PrefixLengthIsConfigured()
    {
        await using var upstream = await TestServer.Upstream(ctx =>
            ctx.Response.WriteAsync(ctx.Request.Headers["X-Forwarded-For"].ToString()));
        await using var proxy = await TestServer.Sidecar(upstream.Url,
        [
            "--Proxy:TrustedProxies:0=127.0.0.0/8",
            "--Proxy:IPv6PrefixLength=64",
            "--Proxy:Rate:Limit=1",
            "--Proxy:Rate:Period=00:01:00"
        ], clock: new ManualClock());
        using var client = proxy.Client();

        using var firstReq = new HttpRequestMessage(HttpMethod.Get, "/api");
        firstReq.Headers.Add("X-Forwarded-For", "2001:db8:1:2::1");
        using var first = await client.SendAsync(firstReq);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("2001:db8:1:2::1", await first.Content.ReadAsStringAsync());

        // Different host inside the same /64 shares the bucket and is rate-limited.
        using var secondReq = new HttpRequestMessage(HttpMethod.Get, "/api");
        secondReq.Headers.Add("X-Forwarded-For", "2001:db8:1:2::abcd");
        using var second = await client.SendAsync(secondReq);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);

        // A different /64 prefix gets its own bucket.
        using var thirdReq = new HttpRequestMessage(HttpMethod.Get, "/api");
        thirdReq.Headers.Add("X-Forwarded-For", "2001:db8:1:3::1");
        using var third = await client.SendAsync(thirdReq);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        Assert.Equal("2001:db8:1:3::1", await third.Content.ReadAsStringAsync());

        var metrics = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal(2, metrics.ActiveKeys);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(129)]
    public void InvalidProxyIpv6PrefixLengthFailsAtStartup(int prefix) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Sidecar(new() { IPv6PrefixLength = prefix }, TimeProvider.System, NullLogger<Sidecar>.Instance));

    [Fact]
    public async Task ConcurrentSnapshotsCoalesceToSingleScanUnderContention()
    {
        var clock = new ManualClock();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var breaker = new BlockingCountingBreaker(entered, release);
        var gate = new TrafficGate(
            new RateLimiter(new() { Limit = 100 }, clock),
            breaker,
            100,
            failOpen: true,
            NullLogger.Instance,
            clock,
            TimeSpan.FromMilliseconds(250));

        var results = new Telemetry[16];
        Task workers = Contention.Run(id => results[id] = gate.Snapshot(), workers: 16);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        release.Set();
        await workers;

        Assert.Equal(1, breaker.StateReads);
        Assert.All(results, snap => Assert.Equal("Closed", snap.CircuitState));

        clock.AdvanceMs(249);
        await Contention.Run(id => results[id] = gate.Snapshot(), workers: 16);
        Assert.Equal(1, breaker.StateReads);

        clock.AdvanceMs(1);
        await Contention.Run(id => results[id] = gate.Snapshot(), workers: 16);
        Assert.Equal(2, breaker.StateReads);
    }

    [Fact]
    public void BackwardClockSkewDoesNotPinStaleSnapshotCache()
    {
        var clock = new SkewableClock(initial: 10 * TimeSpan.TicksPerSecond);
        var breaker = new CountingBreaker();
        var gate = new TrafficGate(
            new RateLimiter(new() { Limit = 100 }, clock),
            breaker,
            100,
            failOpen: true,
            NullLogger.Instance,
            clock,
            TimeSpan.FromMilliseconds(250));

        // Cache a snapshot at t = +10s.
        clock.Set(20 * TimeSpan.TicksPerSecond);
        Assert.Equal(0, gate.Snapshot().Allowed);
        Assert.Equal(1, breaker.StateReads);

        // Move clock backward to t = +1s; stale snapshot must refresh instead of staying pinned for 9.25s.
        _ = gate.Enter(ClientKey.FromIPv4(1));
        clock.Set(11 * TimeSpan.TicksPerSecond);
        Telemetry refreshed = gate.Snapshot();
        Assert.Equal(2, breaker.StateReads);
        Assert.Equal(1, refreshed.Allowed);

        // Within 249 ms of the post-skew baseline, cache still coalesces cleanly.
        clock.Set(11 * TimeSpan.TicksPerSecond + 249 * TimeSpan.TicksPerMillisecond);
        Assert.Equal(1, gate.Snapshot().Allowed);
        Assert.Equal(2, breaker.StateReads);
    }

    [Fact]
    public async Task ConcurrentMetricsScrapesCoalesceToSingleScanWithinTtlAndRefreshAfterExpiry()
    {
        var clock = new ManualClock();
        var breaker = new CountingBreaker();
        var gate = new TrafficGate(
            new RateLimiter(new() { Limit = 100 }, clock),
            breaker,
            100,
            failOpen: true,
            NullLogger.Instance,
            clock,
            TimeSpan.FromMilliseconds(250));

        await using var upstream = await TestServer.Upstream(ctx => ctx.Response.WriteAsync("ok"));
        await using var proxy = await TestServer.Sidecar(upstream.Url, gate: gate, clock: clock);
        using var client = proxy.Client();

        Telemetry[] firstBatch = await Task.WhenAll(
            Enumerable.Range(0, 32).Select(_ => client.GetFromJsonAsync<Telemetry>("/metrics")));
        Assert.Equal(1, breaker.StateReads);
        Assert.All(firstBatch, snap => Assert.Equal("Closed", snap.CircuitState));

        // Still inside the 250 ms TTL window: concurrent scrapes reuse the cached snapshot without scanning.
        clock.AdvanceMs(249);
        Telemetry[] cachedBatch = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => client.GetFromJsonAsync<Telemetry>("/metrics")));
        Assert.Equal(1, breaker.StateReads);
        Assert.All(cachedBatch, snap => Assert.Equal(0, snap.Allowed));

        // Record traffic, then advance past TTL: concurrent scrapes trigger exactly one refresh scan.
        Assert.Equal("ok", await client.GetStringAsync("/api"));
        clock.AdvanceMs(1);
        Telemetry[] refreshedBatch = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => client.GetFromJsonAsync<Telemetry>("/metrics")));
        Assert.Equal(2, breaker.StateReads);
        Assert.All(refreshedBatch, snap =>
        {
            Assert.Equal(1, snap.Allowed);
            Assert.Equal(1, snap.ActiveKeys);
        });
    }

    [Fact]
    public async Task MetricsAllowedNetworksEnforcesDirectPeerAclAndIgnoresSpoofedForwardedHeaders()
    {
        await using var upstream = await TestServer.Upstream(ctx => ctx.Response.WriteAsync("ok"));

        // Allow only 10.0.0.0/8 (not loopback 127.0.0.1); even with TrustedProxies=127.0.0.0/8 and
        // X-Forwarded-For: 10.0.0.5, direct socket peer 127.0.0.1 must receive 403 Forbidden.
        await using var deniedProxy = await TestServer.Sidecar(upstream.Url,
        [
            "--Proxy:TrustedProxies:0=127.0.0.0/8",
            "--Proxy:MetricsAllowedNetworks:0=10.0.0.0/8",
            "--Proxy:MetricsAllowedNetworks:1=2001:db8::/32"
        ]);
        using var deniedClient = deniedProxy.Client();
        using var spoofedGet = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        spoofedGet.Headers.Add("X-Forwarded-For", "10.0.0.5");
        using var forbiddenGet = await deniedClient.SendAsync(spoofedGet);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenGet.StatusCode);

        using var forbiddenHead = await deniedClient.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/metrics"));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenHead.StatusCode);

        using var forbiddenPost = await deniedClient.PostAsync("/metrics", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenPost.StatusCode);

        // /healthz remains accessible for local liveness checks.
        using var health = await deniedClient.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // Allowing loopback permits GET and HEAD /metrics from 127.0.0.1.
        await using var allowedProxy = await TestServer.Sidecar(upstream.Url,
        [
            "--Proxy:MetricsAllowedNetworks:0=127.0.0.1",
            "--Proxy:MetricsAllowedNetworks:1=::1"
        ]);
        using var allowedClient = allowedProxy.Client();
        using var okGet = await allowedClient.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, okGet.StatusCode);
        using var okHead = await allowedClient.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/metrics"));
        Assert.Equal(HttpStatusCode.OK, okHead.StatusCode);

        // Invalid MetricsAllowedNetworks CIDR fails fast at startup.
        Assert.Throws<FormatException>(() =>
            ProxyHost.Build(["--Proxy:MetricsAllowedNetworks:0=192.0.2.0/99"]));
    }

    private static string Header(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.GetValues(name));

    private static void AssertDecisionHeaders(HttpResponseMessage response)
    {
        foreach (string field in new[] { "Limit", "Remaining", "Reset" })
            Assert.True(long.Parse(Header(response, $"X-RateLimit-{field}")) >= 0);
    }

    private sealed class FaultyLimiter : IRateLimiter
    {
        public RateLimitDecision TryAcquire(ClientKey key) => throw new InvalidOperationException("test failure");
    }

    private sealed class CountingBreaker : ICircuitBreaker
    {
        private int _stateReads;
        public int StateReads => Volatile.Read(ref _stateReads);

        public CircuitState State
        {
            get
            {
                Interlocked.Increment(ref _stateReads);
                return CircuitState.Closed;
            }
        }

        public bool TryEnter(out CircuitPermit permit)
        {
            permit = default;
            return true;
        }

        public void Complete(CircuitPermit permit, bool failed, TimeSpan timeToFirstByte) { }
        public void Abandon(CircuitPermit permit) { }
    }

    private sealed class BlockingCountingBreaker(ManualResetEventSlim entered, ManualResetEventSlim release) : ICircuitBreaker
    {
        private int _stateReads;
        public int StateReads => Volatile.Read(ref _stateReads);

        public CircuitState State
        {
            get
            {
                if (Interlocked.Increment(ref _stateReads) == 1)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                }
                return CircuitState.Closed;
            }
        }

        public bool TryEnter(out CircuitPermit permit)
        {
            permit = default;
            return true;
        }

        public void Complete(CircuitPermit permit, bool failed, TimeSpan timeToFirstByte) { }
        public void Abandon(CircuitPermit permit) { }
    }

    private sealed class SkewableClock(long initial) : TimeProvider
    {
        private long _ticks = initial;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public void Set(long ticks) => Volatile.Write(ref _ticks, ticks);
    }
}
