using Limiter.Proxy;

namespace Limiter.Demo;

/// <summary>The public probe enters the production sidecar. Only this process-local
/// origin is reachable and the server chooses one of three fixed paths.</summary>
public sealed class ProbeUpstream(ILogger<Sidecar> logger) : IHostedService, IAsyncDisposable
{
    private WebApplication? _upstream;
    private Sidecar? _proxy;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0").PreferHostingUrls(true);
        var app = _upstream = builder.Build();
        app.MapPost("/ok", () => Results.Json(new { status = "ok" }));
        app.MapPost("/fail", () => Results.Json(new { status = "injected failure" }, statusCode: 500));
        app.MapPost("/slow", async (CancellationToken token) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500), token);
            return Results.Json(new { status = "slow" });
        });
        await app.StartAsync(cancellationToken);
        _proxy = new(new() { Upstream = app.Urls.Single(), FirstByteTimeout = TimeSpan.FromSeconds(5) },
            TimeProvider.System, logger);
    }

    public async Task ForwardAsync(HttpContext context, Sandbox session)
    {
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!session.TryProbe(out var gate, out var path))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = "1";
            context.Response.Headers["X-Demo-Cap"] = "probe";
            return;
        }
        try
        {
            context.Request.PathBase = "";
            context.Request.Path = path;
            context.Request.QueryString = QueryString.Empty;
            context.Request.Headers.Clear();
            context.Response.Headers.CacheControl = "no-store";
            await _proxy!.ForwardAsync(context, gate);
        }
        finally { session.EndProbe(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_upstream != null) await _upstream.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _proxy, null)?.Dispose();
        if (Interlocked.Exchange(ref _upstream, null) is { } upstream)
            await upstream.DisposeAsync();
    }
}
