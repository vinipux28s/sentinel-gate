using System.Buffers;
using System.Net;
using Limiter.Core;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;

namespace Limiter.Proxy;

/// <summary>Reusable Kestrel request handler. A single client owns the upstream connection pool.</summary>
public sealed class Sidecar : IDisposable
{
    private readonly ProxySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly HttpClient _client;
    private readonly ClientIdentity _identity;
    private readonly string _origin;

    public Sidecar(ProxySettings settings, TimeProvider clock, ILogger<Sidecar> logger)
    {
        _origin = settings.ValidateOrigin();
        _settings = settings;
        _clock = clock;
        _log = logger;
        _identity = new(settings.TrustedProxies, settings.IPv6PrefixLength);
        _client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = settings.ConnectTimeout,
            PooledConnectionLifetime = settings.ConnectionLifetime,
            MaxConnectionsPerServer = settings.MaxConnections
        })
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Optionally choose a path after admission. The origin remains fixed.</summary>
    public async Task ForwardAsync(HttpContext context, TrafficGate gate, Func<PathString>? selectPath = null)
    {
        ClientKey key = _identity.ResolveKey(
            context.Connection.RemoteIpAddress,
            context.Request.Headers["X-Forwarded-For"],
            out IPAddress? resolvedClient,
            out bool trustedPeer);
        Admission admission = gate.Enter(key);
        HttpResponse response = context.Response;
        ForwardingHeaders.SetDecision(response, admission.Decision);
        if (!admission.Admitted)
        {
            response.StatusCode = admission.RejectionStatus;
            response.Headers.CacheControl = "no-store";
            if (response.StatusCode == StatusCodes.Status429TooManyRequests)
                response.Headers.RetryAfter = ForwardingHeaders.Seconds(admission.Decision.RetryAfterMs);
            else if (admission.CircuitOpen)
                response.Headers["X-Circuit-State"] = "Open";
            return;
        }

        IPAddress client = resolvedClient ??
            ClientIdentity.Normalize(context.Connection.RemoteIpAddress ?? IPAddress.None);
        long? start = null;
        bool recorded = false;
        byte[]? buffer = null;
        DownstreamBodyContent? bodyContent = null;
        CancellationTokenSource? activeDeadline = null;
        HttpResponseMessage? upstream = null;
        Stream? body = null;
        try
        {
            string pathAndQuery = selectPath is not null
                ? UriHelper.BuildRelative(context.Request.PathBase, selectPath(), context.Request.QueryString)
                : context.Request.GetEncodedPathAndQuery();
            start = SampleTimestamp(_clock, gate);

            // Concatenation keeps the destination authority fixed even for paths starting with //.
            string target = _origin + pathAndQuery;
            using var request = new HttpRequestMessage(HttpMethod.Parse(context.Request.Method), target);
            bool hasStreamBody =
                context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true ||
                context.Request.ContentLength > 0;

            int read;
            var firstByteDeadline = CreateTimerSource(_clock, _settings.FirstByteTimeout);
            var firstByteAbort = LinkAbort(context.RequestAborted, firstByteDeadline);
            activeDeadline = firstByteDeadline;
            try
            {
                if (hasStreamBody)
                {
                    bodyContent = new DownstreamBodyContent(
                        context.Request.Body, _settings.FirstByteTimeout, _clock, gate,
                        firstByteDeadline, context.RequestAborted, start.HasValue);
                }

                ForwardingHeaders.CopyRequest(
                    context, request, bodyContent, client,
                    _identity.Scheme(context, trustedPeer),
                    ClientIdentity.ForwardedHost(context.Request, trustedPeer));

                upstream = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, firstByteDeadline.Token);
                bodyContent?.OnHeadersReceived();
                body = await upstream.Content.ReadAsStreamAsync(firstByteDeadline.Token);

                // Headers can be flushed long before the first LLM token. For a bodyless
                // response, EOF is the only signal. Never wait for the rest of the stream.
                buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
                read = await body.ReadAsync(buffer, firstByteDeadline.Token);
            }
            finally
            {
                firstByteAbort.Dispose();
                if (!firstByteDeadline.IsCancellationRequested)
                {
                    activeDeadline = null;
                    firstByteDeadline.Dispose();
                }
            }

            if (activeDeadline is not null)
            {
                // Timer fired after the first body read already succeeded; retire it before streaming.
                activeDeadline.Dispose();
                activeDeadline = null;
            }

            gate.Complete(admission, (int)upstream.StatusCode >= 500, Elapsed(gate, start, bodyContent));
            recorded = true;
            ForwardingHeaders.CopyResponse(response, upstream, _clock);

            if (read > 0)
            {
                var idleDeadline = CreateTimerSource(_clock, Timeout.InfiniteTimeSpan);
                var idleAbort = LinkAbort(context.RequestAborted, idleDeadline);
                activeDeadline = idleDeadline;
                try
                {
                    while (read > 0)
                    {
                        await response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                        ValueTask<int> nextRead = body.ReadAsync(buffer, idleDeadline.Token);
                        if (nextRead.IsCompleted)
                        {
                            read = await nextRead;
                        }
                        else
                        {
                            await response.Body.FlushAsync(context.RequestAborted);
                            idleDeadline.CancelAfter(_settings.StreamIdleTimeout);
                            read = await nextRead;
                            if (read > 0)
                            {
                                // Retire any armed CTS so an in-flight timer callback cannot poison later chunks.
                                idleAbort.Dispose();
                                idleDeadline.Dispose();
                                idleDeadline = CreateTimerSource(_clock, Timeout.InfiniteTimeSpan);
                                idleAbort = LinkAbort(context.RequestAborted, idleDeadline);
                                activeDeadline = idleDeadline;
                            }
                        }
                    }
                }
                finally
                {
                    idleAbort.Dispose();
                    if (!idleDeadline.IsCancellationRequested)
                    {
                        activeDeadline = null;
                        idleDeadline.Dispose();
                    }
                }
            }
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!recorded) gate.Abandon(admission);
            _log.LogDebug(ex, "Downstream disconnected");
        }
        catch (Exception) when (bodyContent?.DownstreamTimedOut == true)
        {
            if (!recorded) gate.Abandon(admission);
            Fail(context, StatusCodes.Status408RequestTimeout, admission.Decision);
        }
        catch (Exception ex) when (ex.GetBaseException() is BadHttpRequestException badRequest)
        {
            if (!recorded) gate.Abandon(admission);
            Fail(context, badRequest.StatusCode, admission.Decision);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (recorded) gate.StreamError();
            else gate.Complete(admission, true, Elapsed(gate, start, bodyContent));
            int status = ex is OperationCanceledException || activeDeadline?.IsCancellationRequested == true
                ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway;
            _log.LogWarning("Upstream transport error {ErrorType}, status {Status}", ex.GetType().Name, status);
            Fail(context, status, admission.Decision);
        }
        catch
        {
            if (!recorded) gate.Abandon(admission);
            throw;
        }
        finally
        {
            activeDeadline?.Dispose();
            if (body is not null) await body.DisposeAsync();
            upstream?.Dispose();
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static long? SampleTimestamp(TimeProvider clock, TrafficGate gate)
    {
        try { return clock.GetTimestamp(); }
        catch (Exception ex)
        {
            gate.InternalFault(ex);
            return null;
        }
    }

    private TimeSpan? Elapsed(TrafficGate gate, long? start, DownstreamBodyContent? bodyContent)
    {
        if (!start.HasValue) return null;
        try
        {
            TimeSpan total = _clock.GetElapsedTime(start.Value);
            long downstreamTicks = bodyContent?.GetDownstreamTicks() ?? 0L;
            long upstreamTicks = Math.Max(0L, total.Ticks - downstreamTicks);
            return TimeSpan.FromTicks(upstreamTicks);
        }
        catch (Exception ex)
        {
            gate.InternalFault(ex);
            return null;
        }
    }

    private static CancellationTokenSource CreateTimerSource(TimeProvider clock, TimeSpan delay) =>
        ReferenceEquals(clock, TimeProvider.System)
            ? (delay == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(delay))
            : new CancellationTokenSource(delay, clock);

    private static CancellationTokenRegistration LinkAbort(CancellationToken abort, CancellationTokenSource target) =>
        abort.CanBeCanceled
            ? abort.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), target)
            : default;

    private static void Fail(HttpContext context, int status, RateLimitDecision decision)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }
        context.Response.Clear();
        context.Response.StatusCode = status;
        ForwardingHeaders.SetDecision(context.Response, decision);
    }

    public void Dispose() => _client.Dispose();

    private sealed class DownstreamBodyContent(
        Stream source,
        TimeSpan timeout,
        TimeProvider clock,
        TrafficGate gate,
        CancellationTokenSource upstreamDeadline,
        CancellationToken requestAborted,
        bool trackTiming) : HttpContent
    {
        private long _downstreamTicks;
        private long _activeReadStart;
        private int _readingDownstream;
        private int _headersReceived;
        private int _pausedUpstream;
        private int _downstreamTimedOut;

        public bool DownstreamTimedOut => Volatile.Read(ref _downstreamTimedOut) != 0;

        public void OnHeadersReceived()
        {
            Volatile.Write(ref _headersReceived, 1);
            if (Interlocked.Exchange(ref _pausedUpstream, 0) != 0)
                upstreamDeadline.CancelAfter(timeout);
        }

        public long GetDownstreamTicks()
        {
            if (!trackTiming) return 0L;
            long completed = Interlocked.Read(ref _downstreamTicks);
            if (Volatile.Read(ref _readingDownstream) != 0)
            {
                long activeStart = Interlocked.Read(ref _activeReadStart);
                completed += Math.Max(0L, clock.GetElapsedTime(activeStart).Ticks);
            }
            return completed;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            using var uploadDeadline = CreateTimerSource(clock, timeout);
            using var uploadAbort = LinkAbort(requestAborted, uploadDeadline);
            using var callerAbort = LinkAbort(cancellationToken, uploadDeadline);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                while (true)
                {
                    if (Volatile.Read(ref _headersReceived) == 0)
                    {
                        Volatile.Write(ref _pausedUpstream, 1);
                        upstreamDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (Volatile.Read(ref _headersReceived) != 0 &&
                            Interlocked.Exchange(ref _pausedUpstream, 0) != 0)
                        {
                            upstreamDeadline.CancelAfter(timeout);
                        }
                    }

                    long? readStart = trackTiming ? SampleTimestamp(clock, gate) : null;
                    if (readStart.HasValue)
                    {
                        Interlocked.Exchange(ref _activeReadStart, readStart.Value);
                        Volatile.Write(ref _readingDownstream, 1);
                    }

                    int read;
                    try
                    {
                        read = await source.ReadAsync(buffer, uploadDeadline.Token);
                    }
                    catch (OperationCanceledException) when (
                        !requestAborted.IsCancellationRequested &&
                        !cancellationToken.IsCancellationRequested &&
                        uploadDeadline.IsCancellationRequested)
                    {
                        Volatile.Write(ref _downstreamTimedOut, 1);
                        throw;
                    }
                    finally
                    {
                        Volatile.Write(ref _readingDownstream, 0);
                        if (readStart.HasValue)
                        {
                            try
                            {
                                long delta = Math.Max(0L, clock.GetElapsedTime(readStart.Value).Ticks);
                                Interlocked.Add(ref _downstreamTicks, delta);
                            }
                            catch (Exception ex) { gate.InternalFault(ex); }
                        }
                        if (Interlocked.Exchange(ref _pausedUpstream, 0) != 0)
                            upstreamDeadline.CancelAfter(timeout);
                    }

                    if (read == 0) break;
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
