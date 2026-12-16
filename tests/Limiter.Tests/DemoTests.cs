using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Limiter.Demo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Limiter.Tests;

public sealed class DemoTests
{
    [Theory]
    [InlineData(TrafficPreset.Steady)]
    [InlineData(TrafficPreset.Burst)]
    [InlineData(TrafficPreset.Spike)]
    public void GeneratorRespectsRollingCapsAndStopsAtThirtySeconds(TrafficPreset preset)
    {
        var clock = new ManualClock();
        var session = new Sandbox(clock, NullLogger.Instance);
        session.ChangeChaos(ChaosMode.Slow);
        Assert.True(session.Start(preset));
        Assert.False(session.Start(preset));
        var samples = new Queue<long>();
        for (int i = 0; i < 1500; i++)
        {
            session.Tick();
            var state = session.Snapshot();
            Assert.True(state.Running);
            long count = Total(state);
            if (samples.Count == 50)
                Assert.InRange(count - samples.Dequeue(), 0, Sandbox.MaxSimulationRps);
            samples.Enqueue(count);
            Assert.InRange(state.InFlight, 0, Sandbox.MaxSimulationRps * 2);
            clock.AdvanceMs(20);
        }
        session.Tick();
        var final = session.Snapshot();
        Assert.False(final.Running);
        Assert.Equal(30_000, final.RunMs);
        Assert.Equal(0, final.InFlight);
        Assert.InRange(Total(final), 1, 3000);
        Assert.Equal(1500, final.Metrics.P99);
        Assert.True(final.Metrics.CircuitOpen > 0);
        clock.AdvanceMs(10_000);
        session.Tick();
        Assert.Equal(Total(final), Total(session.Snapshot()));
    }

    [Fact]
    public void RestartsAndConfigurationChangesDoNotResetTheRollingTrafficBudget()
    {
        var clock = new ManualClock();
        var session = new Sandbox(clock, NullLogger.Instance);
        for (int i = 0; i < 50; i++)
        {
            Assert.True(session.Start(TrafficPreset.Burst));
            session.Tick();
            session.Stop();
        }
        Assert.Equal(100, Total(session.Snapshot()));
        Assert.True(session.Configure(new()));
        Assert.True(session.Start(TrafficPreset.Burst));
        session.Tick();
        Assert.Equal(0, Total(session.Snapshot()));
    }

    [Fact]
    public void PoolCapsSessionsAndReclaimsIdleSlotsEvenWithStaleSubscriptions()
    {
        var clock = new ManualClock();
        using var pool = new SessionPool(clock, NullLogger<SessionPool>.Instance);
        Guid id = default;
        var first = pool.Open(ref id)!;
        Assert.True(first.TrySubscribe());
        Assert.False(first.TrySubscribe());
        Assert.Same(first, pool.Open(ref id));
        for (int i = 1; i < SessionPool.Capacity; i++)
        {
            id = default;
            Assert.NotNull(pool.Open(ref id));
        }
        id = default;
        Assert.Null(pool.Open(ref id));
        clock.AdvanceMs(90_000);
        pool.Tick();
        Assert.True(first.Retired);
        Assert.NotNull(pool.Open(ref id));
    }

    [Fact]
    public async Task ServerEnforcesSessionControlBodyAndSafetyLimits()
    {
        await using var demo = await TestServer.Start(DemoHost.Build([], TestServer.Configure));
        using var untrusted = demo.Client();
        Assert.Equal(HttpStatusCode.Forbidden, (await untrusted.PostAsync("/api/session", null)).StatusCode);
        untrusted.DefaultRequestHeaders.Add("X-Sandbox", "1");
        Assert.Equal(HttpStatusCode.Gone, (await untrusted.PostAsync("/api/probe", null)).StatusCode);
        for (int i = 0; i < 5; i++)
        {
            using var visitor = await Visitor(demo);
            using var invalid = await visitor.PostAsJsonAsync("/api/config", new { rate = 1_000_000 });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var body = await visitor.PostAsync("/api/probe", new StringContent("ignored"));
            Assert.Equal(HttpStatusCode.BadRequest, body.StatusCode);
        }
        using var blocked = await untrusted.PostAsync("/api/session", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
    }

    [Fact]
    public async Task ProbeUsesRealProxyAndAnIsolatedPolicyPerVisitor()
    {
        await using var demo = await TestServer.Start(DemoHost.Build([], TestServer.Configure));
        using var visitor = await Visitor(demo);
        using var other = await Visitor(demo);
        using var config = await visitor.PostAsJsonAsync("/api/config",
            new { algorithm = "TokenBucket", rate = 1, burst = 1 });
        Assert.Equal(HttpStatusCode.NoContent, config.StatusCode);
        using var first = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("1", Assert.Single(first.Headers.GetValues("X-RateLimit-Limit")));
        using var second = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.NotNull(second.Headers.RetryAfter);
        using var isolated = await other.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.OK, isolated.StatusCode);
        Assert.Equal("5", Assert.Single(isolated.Headers.GetValues("X-RateLimit-Limit")));
        Assert.Equal(HttpStatusCode.NoContent, (await other.PostAsync("/api/chaos/Failures", null)).StatusCode);
        for (int i = 0; i < 3; i++)
        {
            using var probe = await other.PostAsync("/api/probe", null);
            Assert.Equal(i % 2 == 0 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK, probe.StatusCode);
        }
        using var blocked = await other.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        Assert.Equal("Open", Assert.Single(blocked.Headers.GetValues("X-Circuit-State")));
    }

    [Fact]
    public async Task DeniedProbesDoNotAdvanceAlternatingUpstreamFailures()
    {
        var clock = new ManualClock();
        await using var demo = await TestServer.Start(DemoHost.Build([], builder =>
        {
            TestServer.Configure(builder);
            builder.Services.AddSingleton<TimeProvider>(clock);
        }));
        using var visitor = await Visitor(demo);
        using var config = await visitor.PostAsJsonAsync("/api/config", new { rate = 1, burst = 1 });
        config.EnsureSuccessStatusCode();
        using var chaos = await visitor.PostAsync("/api/chaos/Failures", null);
        chaos.EnsureSuccessStatusCode();
        using var first = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        using var denied = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        clock.AdvanceMs(1000);
        using var next = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task SseReportsLiveCountersAndOnlyAllowsOneSubscription()
    {
        await using var demo = await TestServer.Start(DemoHost.Build([], TestServer.Configure));
        using var visitor = await Visitor(demo);
        using var events = await visitor.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", events.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await events.Content.ReadAsStreamAsync());
        using var first = await ReadEvent(reader);
        Assert.False(first.RootElement.GetProperty("running").GetBoolean());
        using var duplicate = await visitor.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await visitor.PostAsync("/api/start/Burst", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await visitor.PostAsync("/api/start/Steady", null)).StatusCode);
        for (int i = 0; i < 10; i++)
        {
            using var update = await ReadEvent(reader);
            var metrics = update.RootElement.GetProperty("metrics");
            if (metrics.GetProperty("dropped").GetInt64() == 0) continue;
            Assert.True(update.RootElement.GetProperty("running").GetBoolean());
            Assert.True(metrics.GetProperty("allowed").GetInt64() > 0);
            Assert.True(update.RootElement.GetProperty("heapMb").GetDouble() > 0);
            Assert.Equal(4, metrics.GetProperty("activeKeys").GetInt32());
            Assert.Equal(HttpStatusCode.NoContent, (await visitor.PostAsync("/api/stop", null)).StatusCode);
            return;
        }
        Assert.Fail("No traffic observed over the SSE stream.");
    }

    [Fact]
    public async Task HttpProbeAndSampleBudgetsAreIndependentAndCannotBeResetByConfiguration()
    {
        var clock = new ManualClock();
        await using var demo = await TestServer.Start(DemoHost.Build([], builder =>
        {
            TestServer.Configure(builder);
            builder.Services.AddSingleton<TimeProvider>(clock);
        }));
        using var visitor = await Visitor(demo);
        for (int i = 0; i < 20; i++)
        {
            using var sample = await visitor.PostAsync("/api/forms", null);
            Assert.Equal(HttpStatusCode.OK, sample.StatusCode);
            using var probe = await visitor.PostAsync("/api/probe", null);
            Assert.False(probe.Headers.Contains("X-Demo-Cap"));
        }
        using var config = await visitor.PostAsJsonAsync("/api/config", new { rate = 100, burst = 100 });
        Assert.Equal(HttpStatusCode.NoContent, config.StatusCode);
        using var limited = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("probe", Assert.Single(limited.Headers.GetValues("X-Demo-Cap")));
        using var sampleLimit = await visitor.GetAsync("/api/chat");
        Assert.Equal(HttpStatusCode.TooManyRequests, sampleLimit.StatusCode);
        clock.AdvanceMs(1000);
        using var recovered = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await visitor.PostAsync("/api/forms", null)).StatusCode);
    }

    [Fact]
    public async Task SlowRealProbesHaveACeilingOnConcurrentUpstreamRequests()
    {
        await using var demo = await TestServer.Start(DemoHost.Build([], TestServer.Configure));
        using var visitor = await Visitor(demo);
        using var policy = await visitor.PostAsJsonAsync("/api/config", new { rate = 100, burst = 100 });
        policy.EnsureSuccessStatusCode();
        using var chaos = await visitor.PostAsync("/api/chaos/Slow", null);
        chaos.EnsureSuccessStatusCode();
        var results = await Task.WhenAll(Enumerable.Range(0, 11).Select(async _ =>
        {
            using var response = await visitor.PostAsync("/api/probe", null);
            return (response.StatusCode, SafetyCap: response.Headers.Contains("X-Demo-Cap"));
        }));
        Assert.Equal(10, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.TooManyRequests && r.SafetyCap);
        using var open = await visitor.PostAsync("/api/probe", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, open.StatusCode);
        Assert.Equal("Open", Assert.Single(open.Headers.GetValues("X-Circuit-State")));
    }

    private static long Total(DemoSnapshot snapshot) =>
        snapshot.Metrics.Allowed + snapshot.Metrics.Dropped + snapshot.Metrics.CircuitOpen;

    private static async Task<HttpClient> Visitor(TestServer demo)
    {
        var client = demo.Client();
        client.DefaultRequestHeaders.Add("X-Sandbox", "1");
        using var opened = await client.PostAsync("/api/session", null);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        return client;
    }

    private static async Task<JsonDocument> ReadEvent(StreamReader reader)
    {
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.NotNull(line);
        Assert.StartsWith("data: ", line);
        Assert.Equal("", await reader.ReadLineAsync());
        return JsonDocument.Parse(line[6..]);
    }
}
