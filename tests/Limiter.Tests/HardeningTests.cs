using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Limiter.Core;
using Limiter.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

namespace Limiter.Tests;

public sealed class HardeningTests
{
    [Fact]
    public void PublicCoreEntryPointsThrowArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ClientKey.FromAddress(null!));
        Assert.Throws<ArgumentNullException>(() => new RateLimiter(null!));
        Assert.Throws<ArgumentNullException>(() => new CircuitBreaker(null!));
    }

    [Fact]
    public void NegativeClockSkewAndExtremeJumpsDoNotBypassCooldownOrCorruptBreakerState()
    {
        var clock = new MutableClock(initial: 50_000_000);
        var breaker = new CircuitBreaker(new()
        {
            MinimumCalls = 1,
            OpenDuration = TimeSpan.FromSeconds(1)
        }, clock);

        // Move clock backward below _origin before and during Open.
        clock.Set(10_000_000);
        Assert.True(breaker.TryEnter(out var first));
        breaker.Complete(first, failed: true, TimeSpan.Zero);
        Assert.Equal(CircuitState.Open, breaker.State);
        Assert.False(breaker.TryEnter(out _));

        // Still below _origin + 1s; must remain Open.
        clock.Set(50_000_000 + TimeSpan.TicksPerMillisecond * 999);
        Assert.False(breaker.TryEnter(out _));

        clock.Set(50_000_000 + TimeSpan.TicksPerSecond);
        Assert.True(breaker.TryEnter(out var probe));
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        breaker.Complete(probe, failed: false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);

        // Jump beyond 46-bit milliseconds (> 2,231 years) and ensure Trip caps deadlineMs cleanly.
        long huge = 50_000_000L + ((1L << 47) * TimeSpan.TicksPerMillisecond);
        clock.Set(huge);
        Assert.True(breaker.TryEnter(out var second));
        breaker.Complete(second, failed: true, TimeSpan.Zero);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        Assert.True(breaker.TryEnter(out var cappedProbe));
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        breaker.Complete(cappedProbe, failed: false, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Theory]
    [InlineData(RateAlgorithm.Gcra)]
    [InlineData(RateAlgorithm.TokenBucket)]
    [InlineData(RateAlgorithm.SlidingWindow)]
    public async Task ContendedCasRetryAcrossIdleTimeoutResetsQuotaAndAvoidsTokenClockWrap(RateAlgorithm algorithm)
    {
        // For TokenBucket with Limit = 60_001 / 1s, 48-bit scaled ticks wrap around ~7.81 minutes.
        // IdleTimeout = 5 minutes is valid; a 7.81-minute stall during CAS retry must reset via expiry, not wrap.
        int limit = algorithm == RateAlgorithm.TokenBucket ? 60_001 : 4;
        int burst = 2;
        var idle = TimeSpan.FromMinutes(5);
        long wrapTicks = algorithm == RateAlgorithm.TokenBucket
            ? ((1L << 48) / limit) + TimeSpan.TicksPerMillisecond
            : idle.Ticks + TimeSpan.TicksPerMinute;

        var key = ClientKey.FromIPv4(99);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new RetryStallClock(entered, release, wrapTicks);
        var limiter = new RateLimiter(new()
        {
            Algorithm = algorithm,
            Limit = limit,
            Period = algorithm == RateAlgorithm.TokenBucket ? TimeSpan.FromSeconds(1) : TimeSpan.FromHours(1),
            Burst = algorithm == RateAlgorithm.SlidingWindow ? 0 : burst,
            ShardCount = 1,
            MaxKeysPerShard = 2,
            IdleTimeout = idle
        }, clock);

        // Seed the key so 1 permit remains (capacity = 2 for Gcra/TokenBucket, 4 for SlidingWindow).
        int capacity = algorithm == RateAlgorithm.SlidingWindow ? limit : burst;
        for (int i = 0; i < capacity - 1; i++)
            Assert.True(limiter.TryAcquire(key).IsAllowed);

        // Arm the stall hook on worker A's initial hit timestamp read so worker B wins the CAS first,
        // forcing worker A onto the retry path where the clock has jumped past IdleTimeout / 48-bit wrap.
        clock.TrapThread();
        Task<RateLimitDecision> stalledWorker = Task.Run(() =>
        {
            clock.AttachCurrentThread();
            return limiter.TryAcquire(key);
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Worker B spends the remaining permit while worker A is paused before its CAS.
        Assert.True(limiter.TryAcquire(key).IsAllowed);
        Assert.False(limiter.TryAcquire(key).IsAllowed);
        release.SetResult();

        RateLimitDecision result = await stalledWorker.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsAllowed);
        Assert.Equal(capacity - 1, result.Remaining);
    }

    [Fact]
    public async Task ConcurrentSnapshotsNeverReadUncommittedZeroLatencySlots()
    {
        var gate = new TrafficGate(new RateLimiter(new() { Limit = 10_000 }), new CircuitBreaker(new()),
            10_000, failOpen: true, NullLogger.Instance);
        using var stop = new CancellationTokenSource();
        Task reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                Telemetry snap = gate.Snapshot();
                if (snap.P99 > 0)
                {
                    Assert.Equal(120, snap.P50);
                    Assert.Equal(120, snap.P95);
                    Assert.Equal(120, snap.P99);
                }
            }
        });

        try
        {
            await Contention.Run(id =>
            {
                for (int i = 0; i < 32; i++)
                {
                    Admission admission = gate.Enter(ClientKey.FromIPv4((uint)(id * 64 + i)));
                    gate.Complete(admission, failed: false, TimeSpan.FromMilliseconds(120));
                }
            }, workers: 16);
        }
        finally
        {
            stop.Cancel();
            await reader;
        }

        Telemetry final = gate.Snapshot();
        Assert.Equal(120, final.P50);
    }

    [Fact]
    public async Task SlowDownstreamRequestBodyDoesNotInflateTtfbOrTripCircuitBreaker()
    {
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            string payload = await reader.ReadToEndAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsync($"ack:{payload.Length}");
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url,
        [
            "--Proxy:Circuit:MinimumCalls=1",
            "--Proxy:Circuit:SlowThreshold=00:00:00.200",
            "--Proxy:Circuit:OpenDuration=00:01:00"
        ]);
        using var client = proxy.Client();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/upload")
        {
            Content = new DelayedUploadContent(delayBeforeFinalChunk: TimeSpan.FromMilliseconds(450))
        };
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ack:11", await response.Content.ReadAsStringAsync());

        var metrics = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal("Closed", metrics.CircuitState);
        Assert.Equal(0, metrics.Failed);
        Assert.True(metrics.P99 < 200, $"Expected upstream TTFB < 200ms without client upload delay, got {metrics.P99}ms");
    }

    [Fact]
    public async Task StalledDownstreamUploadReturns408AndReleasesHalfOpenRecoveryProbe()
    {
        var clock = new ManualClock();
        int call = 0;
        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                ctx.Response.StatusCode = 500;
                return;
            }
            using var reader = new StreamReader(ctx.Request.Body);
            await reader.ReadToEndAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsync("healthy");
        });
        await using var proxy = await TestServer.Sidecar(upstream.Url,
        [
            "--Proxy:Circuit:MinimumCalls=1",
            "--Proxy:Circuit:ProbeCount=1",
            "--Proxy:FirstByteTimeout=00:00:00.250"
        ], clock: clock);
        using var client = proxy.Client();

        // Trip the circuit open, then advance past OpenDuration so only 1 recovery probe is available.
        using var fail = await client.GetAsync("/fail");
        Assert.Equal(HttpStatusCode.InternalServerError, fail.StatusCode);
        clock.AdvanceMs(5000);

        // Stalled upload grabs the recovery probe and times out waiting on the downstream body.
        // Use a raw TCP socket because HttpClient will not read an early 408 response while its
        // own request content Task.Delay is still awaiting client-side.
        var proxyUri = new Uri(proxy.Url);
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(proxyUri.Host, proxyUri.Port);
            await using NetworkStream net = tcp.GetStream();
            byte[] partialRequest = Encoding.ASCII.GetBytes(
                $"POST /upload HTTP/1.1\r\nHost: {proxyUri.Authority}\r\nContent-Length: 16\r\n\r\npart");
            await net.WriteAsync(partialRequest);
            await net.FlushAsync();

            using var rawReader = new StreamReader(net, Encoding.ASCII);
            string? statusLine = await rawReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("HTTP/1.1 408 Request Timeout", statusLine);
            string rawHeaders = await rawReader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("X-RateLimit-Limit:", rawHeaders, StringComparison.OrdinalIgnoreCase);
        }

        // The recovery probe was abandoned rather than failed, so a healthy request recovers immediately.
        Assert.Equal("healthy", await client.GetStringAsync("/ok"));
        var metrics = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal("Closed", metrics.CircuitState);
        Assert.Equal(1, metrics.Failed);
    }

    [Fact]
    public async Task VirtualTimeProviderControlsRetryAfterAndLateTimerCallbackCannotPoisonActiveStream()
    {
        var virtualClock = new VirtualTimerClock(new DateTimeOffset(2015, 10, 21, 7, 28, 0, TimeSpan.Zero));
        var nextChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyForSecondChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Test headerless 429 HTTP-date Retry-After against a raw TCP origin that omits the Date header
        // (Kestrel always injects a wall-clock Date header during response serialization).
        using (var dateFreeOrigin = new TcpListener(IPAddress.Loopback, 0))
        {
            dateFreeOrigin.Start();
            int originPort = ((IPEndPoint)dateFreeOrigin.LocalEndpoint).Port;
            Task acceptOrigin = Task.Run(async () =>
            {
                using TcpClient accepted = await dateFreeOrigin.AcceptTcpClientAsync();
                await using NetworkStream stream = accepted.GetStream();
                byte[] reqBuf = new byte[512];
                _ = await stream.ReadAsync(reqBuf);
                byte[] raw429 = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 429 Too Many Requests\r\n" +
                    "Retry-After: Wed, 21 Oct 2015 07:28:42 GMT\r\n" +
                    "Content-Length: 4\r\n" +
                    "Connection: close\r\n\r\nwait");
                await stream.WriteAsync(raw429);
            });

            await using var dateFreeProxy = await TestServer.Sidecar($"http://127.0.0.1:{originPort}", clock: virtualClock);
            using var dateFreeClient = dateFreeProxy.Client();
            using var throttled = await dateFreeClient.GetAsync("/throttled");
            Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(42), throttled.Headers.RetryAfter?.Delta);
            await acceptOrigin.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await using var upstream = await TestServer.Upstream(async ctx =>
        {
            if (ctx.Request.Path == "/virtual-timeout")
            {
                slowStarted.TrySetResult();
                var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = ctx.RequestAborted.Register(() => aborted.TrySetResult());
                await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return;
            }

            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: one\n\n");
            await ctx.Response.Body.FlushAsync();
            await nextChunk.Task.WaitAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsync("data: two\n\n");
            await ctx.Response.Body.FlushAsync();
            await readyForSecondChunk.Task.WaitAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsync("data: three\n\n");
        });

        await using var proxy = await TestServer.Sidecar(upstream.Url, clock: virtualClock);
        using var client = proxy.Client();

        // Advancing virtual time fires FirstByteTimeout (default 30s) immediately without real sleep.
        Task<HttpResponseMessage> slowCall = client.GetAsync("/virtual-timeout");
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        virtualClock.Advance(TimeSpan.FromSeconds(30));
        using var timedOut = await slowCall.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);

        using var streamResp = await client.GetAsync("/events", HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await streamResp.Content.ReadAsStreamAsync());
        Assert.Equal("data: one", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        // Deliver chunk two while also firing active timers right on completion to test CTS retirement.
        nextChunk.SetResult();
        Assert.Equal("data: two", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        virtualClock.FireDisposedOrArmedTimersRace();

        readyForSecondChunk.SetResult();
        Assert.Equal("data: three", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var metrics = await client.GetFromJsonAsync<Telemetry>("/metrics");
        Assert.Equal(0, metrics.StreamErrors);
    }

    [Fact]
    public async Task OperationalEndpointsForwardedHeadersBodylessGetAndSelectPathHonorContracts()
    {
        int upstreamHits = 0;
        await using var upstream = await TestServer.Upstream(ctx =>
        {
            Interlocked.Increment(ref upstreamHits);
            string hasContentLength = ctx.Request.Headers.ContainsKey("Content-Length") ? "has-cl" : "no-cl";
            return ctx.Response.WriteAsync(string.Join('|',
                ctx.Request.Method,
                ctx.Request.Path,
                ctx.Request.Headers["X-Forwarded-Proto"],
                ctx.Request.Headers["X-Forwarded-Host"],
                hasContentLength));
        });

        await using var proxy = await TestServer.Sidecar(upstream.Url, ["--Proxy:TrustedProxies:0=127.0.0.0/8"]);
        using var client = proxy.Client();

        // HEAD /healthz and HEAD /metrics succeed locally; POST returns 405 locally without hitting upstream.
        using var headHealth = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/healthz"));
        Assert.Equal(HttpStatusCode.OK, headHealth.StatusCode);
        using var headMetrics = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/metrics"));
        Assert.Equal(HttpStatusCode.OK, headMetrics.StatusCode);
        using var postHealth = await client.PostAsync("/healthz", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postHealth.StatusCode);
        using var postMetrics = await client.PostAsync("/metrics", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postMetrics.StatusCode);
        Assert.Equal(0, upstreamHits);

        // --healthcheck honors dynamic non-8080 --urls as well as wildcard ASPNETCORE_URLS.
        Assert.Equal(0, await ProxyHost.CheckHealthAsync(["--healthcheck", $"--urls={proxy.Url}"]));
        int boundPort = new Uri(proxy.Url).Port;
        Assert.Equal(new Uri($"http://127.0.0.1:{boundPort}/healthz"),
            ProxyHost.ResolveHealthUri([], name => name == "ASPNETCORE_URLS" ? $"http://+:{boundPort}" : null));
        Assert.Equal(new Uri($"http://127.0.0.1:{boundPort}/healthz"),
            ProxyHost.ResolveHealthUri([], name => name == "ASPNETCORE_HTTP_PORTS" ? boundPort.ToString() : null));

        // Bodyless GET with Content-Type omits synthetic Content-Length: 0, parses comma-joined uppercase
        // X-Forwarded-Proto, and forwards X-Forwarded-Host.
        using var rawGet = new HttpRequestMessage(HttpMethod.Get, "/items");
        rawGet.Headers.Host = "edge.example.test";
        rawGet.Headers.Add("X-Forwarded-Proto", "http, HTTPS");
        rawGet.Headers.Add("X-Forwarded-Host", "public.example.test, internal.proxy");
        rawGet.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        using var getResp = await client.SendAsync(rawGet);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Equal("GET|/items|https|public.example.test|no-cl", await getResp.Content.ReadAsStringAsync());

        // Sidecar.ForwardAsync with selectPath does not mutate context.Request.Path in-place.
        using var sidecar = new Sidecar(new() { Upstream = upstream.Url }, TimeProvider.System, NullLogger<Sidecar>.Instance);
        var gate = TrafficGate.Create(new() { Upstream = upstream.Url }, TimeProvider.System, NullLogger.Instance);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        httpContext.Request.Method = "GET";
        httpContext.Request.Scheme = "http";
        httpContext.Request.Host = new HostString("local.example.test");
        httpContext.Request.Path = "/original-path";
        using var responseStream = new MemoryStream();
        httpContext.Response.Body = responseStream;

        await sidecar.ForwardAsync(httpContext, gate, static () => new PathString("/rewritten-path"));
        Assert.Equal(new PathString("/original-path"), httpContext.Request.Path);
        responseStream.Position = 0;
        using var sr = new StreamReader(responseStream);
        Assert.Equal("GET|/rewritten-path|http|local.example.test|no-cl", await sr.ReadToEndAsync());
    }

    [Fact]
    public Task DualStackIdentityAndForwardedSchemeAllocateZeroBytesOnHotPath() =>
        AllocationMeasurement.Run(() =>
        {
            var untrusted = new ClientIdentity([]);
            var trusted = new ClientIdentity(["127.0.0.0/8"]);
            IPAddress dualStackPeer = IPAddress.Loopback.MapToIPv6();
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Scheme = "http";
            ctx.Request.Headers["X-Forwarded-Proto"] = new StringValues("http, HTTPS");

            for (int i = 0; i < 1_000; i++)
            {
                untrusted.ResolveKey(dualStackPeer, StringValues.Empty, out _, out _);
                trusted.Scheme(ctx, peerTrusted: true);
            }

            long before = AllocationMeasurement.Start();
            ClientKey lastKey = default;
            string lastScheme = "";
            for (int i = 0; i < 50_000; i++)
            {
                lastKey = untrusted.ResolveKey(dualStackPeer, StringValues.Empty, out _, out _);
                lastScheme = trusted.Scheme(ctx, peerTrusted: true);
            }
            long delta = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(ClientKey.FromAddress(IPAddress.Loopback), lastKey);
            Assert.Equal("https", lastScheme);
            Assert.Equal(0, delta);
        });

    private sealed class MutableClock(long initial) : TimeProvider
    {
        private long _now = initial;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _now);
        public void Set(long ticks) => Volatile.Write(ref _now, ticks);
    }

    private sealed class RetryStallClock(TaskCompletionSource entered, TaskCompletionSource release, long jumpTicks) : TimeProvider
    {
        private long _now;
        private int _armed;
        private int _targetThreadId;
        private int _hitsOnTarget;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void TrapThread() => Volatile.Write(ref _armed, 1);
        public void AttachCurrentThread() => Volatile.Write(ref _targetThreadId, Environment.CurrentManagedThreadId);

        public override long GetTimestamp()
        {
            if (Volatile.Read(ref _armed) != 0 &&
                Environment.CurrentManagedThreadId == Volatile.Read(ref _targetThreadId))
            {
                int step = Interlocked.Increment(ref _hitsOnTarget);
                if (step == 1)
                {
                    long initial = Volatile.Read(ref _now);
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    return initial;
                }
                if (step == 2)
                {
                    return Interlocked.Add(ref _now, jumpTicks);
                }
            }
            return Volatile.Read(ref _now);
        }
    }

    private sealed class DelayedUploadContent(TimeSpan delayBeforeFinalChunk) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync("hello "u8.ToArray());
            await stream.FlushAsync();
            await Task.Delay(delayBeforeFinalChunk);
            await stream.WriteAsync("world"u8.ToArray());
            await stream.FlushAsync();
        }
    }

    private sealed class VirtualTimerClock(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<Entry> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = new Entry(this, callback, state, dueTime);
            lock (_lock) _timers.Add(entry);
            return entry;
        }

        public void Advance(TimeSpan delta)
        {
            long now = Interlocked.Add(ref _ticks, delta.Ticks);
            Entry[] snapshot;
            lock (_lock) snapshot = [.. _timers];
            foreach (var timer in snapshot) timer.TryFire(now);
        }

        public void FireDisposedOrArmedTimersRace()
        {
            Entry[] snapshot;
            lock (_lock) snapshot = [.. _timers];
            foreach (var timer in snapshot)
            {
                if (timer.Disposed) timer.Fire();
            }
        }

        private sealed class Entry : ITimer
        {
            private readonly VirtualTimerClock _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private long _dueAt;
            private volatile bool _disposed;

            public Entry(VirtualTimerClock owner, TimerCallback callback, object? state, TimeSpan due)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                _dueAt = ComputeDue(owner.GetTimestamp(), due);
            }

            public bool Disposed => _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed) return false;
                Volatile.Write(ref _dueAt, ComputeDue(_owner.GetTimestamp(), dueTime));
                return true;
            }

            public void TryFire(long now)
            {
                if (_disposed) return;
                long due = Volatile.Read(ref _dueAt);
                if (due != long.MaxValue && now >= due &&
                    Interlocked.CompareExchange(ref _dueAt, long.MaxValue, due) == due)
                {
                    _callback(_state);
                }
            }

            public void Fire() => _callback(_state);
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync()
            {
                _disposed = true;
                return default;
            }

            private static long ComputeDue(long now, TimeSpan due) =>
                due == Timeout.InfiniteTimeSpan ? long.MaxValue : now + Math.Max(0L, due.Ticks);
        }
    }
}
