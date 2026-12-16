using System.Buffers;
using System.Net;
using Limiter.Core;
using Microsoft.AspNetCore.Http.Extensions;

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
        _identity = new(settings.TrustedProxies);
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
        IPAddress client = _identity.Resolve(context.Connection.RemoteIpAddress, context.Request.Headers["X-Forwarded-For"]);
        Admission admission = gate.Enter(ClientKey.FromAddress(client));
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

        long? start = null;
        bool recorded = false;
        byte[]? buffer = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        try
        {
            if (selectPath != null) context.Request.Path = selectPath();
            try { start = _clock.GetTimestamp(); }
            catch (Exception ex) { gate.InternalFault(ex); }

            // Concatenation keeps the destination authority fixed even for paths starting with //.
            string target = _origin + context.Request.GetEncodedPathAndQuery();
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
            ForwardingHeaders.CopyRequest(context, request, client, _identity.Scheme(context));

            deadline.CancelAfter(_settings.FirstByteTimeout);
            using var upstream = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            await using var body = await upstream.Content.ReadAsStreamAsync(deadline.Token);

            // Headers can be flushed long before the first LLM token. For a bodyless
            // response, EOF is the only signal. Never wait for the rest of the stream.
            buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            int read = await body.ReadAsync(buffer, deadline.Token);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            gate.Complete(admission, (int)upstream.StatusCode >= 500, Elapsed(gate, start));
            recorded = true;
            ForwardingHeaders.CopyResponse(response, upstream);

            while (read > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
                deadline.CancelAfter(_settings.StreamIdleTimeout);
                read = await body.ReadAsync(buffer, deadline.Token);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!recorded) gate.Abandon(admission);
            _log.LogDebug(ex, "Downstream disconnected");
        }
        catch (Exception ex) when (ex.GetBaseException() is BadHttpRequestException)
        {
            if (!recorded) gate.Abandon(admission);
            Fail(context, ((BadHttpRequestException)ex.GetBaseException()).StatusCode, admission.Decision);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (recorded) gate.StreamError();
            else gate.Complete(admission, true, Elapsed(gate, start));
            int status = ex is OperationCanceledException || deadline.IsCancellationRequested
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
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private TimeSpan? Elapsed(TrafficGate gate, long? start)
    {
        if (!start.HasValue) return null;
        try { return _clock.GetElapsedTime(start.Value); }
        catch (Exception ex)
        {
            gate.InternalFault(ex);
            return null;
        }
    }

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
}
