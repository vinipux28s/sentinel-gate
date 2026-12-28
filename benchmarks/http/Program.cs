using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Limiter.Core;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

string? yarpUpstream = Environment.GetEnvironmentVariable("YARP_UPSTREAM");
if (!string.IsNullOrEmpty(yarpUpstream))
{
    int limit = int.Parse(Environment.GetEnvironmentVariable("YARP_LIMIT") ?? "65535", CultureInfo.InvariantCulture);
    TimeSpan period = TimeSpan.Parse(Environment.GetEnvironmentVariable("YARP_PERIOD") ?? "00:00:00.001", CultureInfo.InvariantCulture);
    bool deniedMode = limit <= 1 && period >= TimeSpan.FromMinutes(1);

    var proxyBuilder = WebApplication.CreateBuilder(args);
    proxyBuilder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);
    proxyBuilder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = static (ctx, _) =>
        {
            ctx.HttpContext.Response.Headers.RetryAfter = "1";
            return ValueTask.CompletedTask;
        };
        options.AddPolicy<IPAddress>("yarp-ip", ctx =>
            RateLimitPartition.GetTokenBucketLimiter(
                ctx.Connection.RemoteIpAddress ?? IPAddress.None,
                _ => new TokenBucketRateLimiterOptions
                {
                    AutoReplenishment = !deniedMode,
                    ReplenishmentPeriod = deniedMode ? period : TimeSpan.FromMilliseconds(100),
                    TokensPerPeriod = deniedMode ? 1 : 1_000_000_000,
                    TokenLimit = deniedMode ? 1 : 1_000_000_000,
                    QueueLimit = 0
                }));
    });
    proxyBuilder.Services.AddReverseProxy()
        .LoadFromMemory(
            [
                new RouteConfig
                {
                    RouteId = "catch-all",
                    ClusterId = "upstream",
                    Match = new RouteMatch { Path = "{**catch-all}" }
                }
            ],
            [
                new ClusterConfig
                {
                    ClusterId = "upstream",
                    HttpClient = new HttpClientConfig { MaxConnectionsPerServer = 256 },
                    Destinations = new Dictionary<string, DestinationConfig>
                    {
                        ["d1"] = new() { Address = yarpUpstream }
                    }
                }
            ]);

    var proxyApp = proxyBuilder.Build();
    proxyApp.UseRateLimiter();
    proxyApp.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).DisableRateLimiting();
    proxyApp.MapReverseProxy().RequireRateLimiting("yarp-ip");
    await proxyApp.RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy<IPAddress>("aspnet-ip", ctx =>
        RateLimitPartition.GetTokenBucketLimiter(
            ctx.Connection.RemoteIpAddress ?? IPAddress.None,
            _ => new TokenBucketRateLimiterOptions
            {
                AutoReplenishment = true,
                ReplenishmentPeriod = TimeSpan.FromMilliseconds(100),
                TokensPerPeriod = 1_000_000_000,
                TokenLimit = 1_000_000_000,
                QueueLimit = 0
            }));
});

var app = builder.Build();
app.UseRateLimiter();
byte[] streamChunk = new byte[1024];
Array.Fill(streamChunk, (byte)'x');
app.MapGet("/", () => Results.Text("ok"));
app.MapGet("/stream", async (HttpContext context) =>
{
    context.Response.ContentType = "application/octet-stream";
    for (int i = 0; i < 4; i++)
    {
        await context.Response.Body.WriteAsync(streamChunk, context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    }
});
var limiter = new Limiter.Core.RateLimiter(new() { Limit = 65535, Period = TimeSpan.FromMilliseconds(1) });
app.MapGet("/limited", (HttpContext context) =>
    limiter.TryAcquire(ClientKey.FromAddress(context.Connection.RemoteIpAddress!)).IsAllowed
        ? Results.Text("ok") : Results.StatusCode(429));
app.MapGet("/limited-aspnet", () => Results.Text("ok")).RequireRateLimiting("aspnet-ip");
await app.RunAsync();
