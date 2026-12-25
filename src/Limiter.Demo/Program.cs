using System.Text.Json;
using System.Text.Json.Serialization;
using Limiter.Proxy;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Limiter.Demo;

public static class DemoHost
{
    private const string Cookie = "sentinel.session";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--healthcheck") return await ProxyHost.CheckHealthAsync(args);
        await using var app = Build(args);
        await app.RunAsync();
        return 0;
    }

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxConcurrentConnections = 128;
            server.Limits.MaxRequestBodySize = 2048;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        });
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<SessionPool>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SessionPool>());
        builder.Services.AddSingleton<ProbeUpstream>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ProbeUpstream>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; " +
                "script-src 'self' https://analytics.oleksandr-vinichenko.com/script.js; " +
                "connect-src 'self' https://analytics.oleksandr-vinichenko.com/api/send; " +
                "object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapMethods("/healthz", ["GET", "HEAD"], () => Results.Ok(new { status = "ok" }));
        MapSamples(app);
        MapSandbox(app);
        return app;
    }

    private static void MapSandbox(WebApplication app)
    {
        var pool = app.Services.GetRequiredService<SessionPool>();
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (invocation, next) =>
        {
            var ctx = invocation.HttpContext;
            ctx.Response.Headers.CacheControl = "no-store";
            if (ctx.Request.Headers["Sec-Fetch-Site"] == "cross-site" ||
                (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Headers["X-Sandbox"] != "1"))
                return Results.StatusCode(403);

            Guid.TryParseExact(ctx.Request.Cookies[Cookie], "N", out var id);
            bool opening = ctx.Request.Path == "/api/session";
            var session = opening ? pool.Open(ref id) : pool.Find(id);
            if (session == null)
                return opening ? Busy(ctx, 10) : Results.StatusCode(StatusCodes.Status410Gone);
            if (ctx.Request.Path != "/api/probe" && !session.TryControl()) return Busy(ctx, 1);
            if (opening)
                ctx.Response.Cookies.Append(Cookie, id.ToString("N"), new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Strict,
                    IsEssential = true,
                    Path = "/api",
                    Secure = ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"] == "https"
                });
            ctx.Items[typeof(Sandbox)] = session;
            return await next(invocation);
        });

        api.MapPost("/session", (HttpContext ctx) => Results.Json(new
        {
            config = Session(ctx).Config,
            snapshot = Session(ctx).Snapshot()
        }));
        api.MapPost("/config", (HttpContext ctx, DemoConfig config) =>
        {
            if (!config.Valid()) return Results.BadRequest();
            return Session(ctx).Configure(config) ? Results.NoContent() : Results.Conflict();
        });
        api.MapPost("/chaos/{mode}", (HttpContext ctx, string mode) =>
        {
            if (!Enum.TryParse<ChaosMode>(mode, true, out var chaos) || !Enum.IsDefined(chaos))
                return Results.BadRequest();
            Session(ctx).ChangeChaos(chaos);
            return Results.NoContent();
        });
        api.MapPost("/start/{name}", (HttpContext ctx, string name) =>
        {
            if (!Enum.TryParse<TrafficPreset>(name, true, out var preset) || !Enum.IsDefined(preset))
                return Results.BadRequest();
            return Session(ctx).Start(preset) ? Results.NoContent() : Results.Conflict();
        });
        api.MapPost("/stop", (HttpContext ctx) =>
        {
            Session(ctx).Stop();
            return Results.NoContent();
        });
        api.MapPost("/probe", async (HttpContext ctx, ProbeUpstream upstream) =>
        {
            await upstream.ForwardAsync(ctx, Session(ctx));
            return Results.Empty;
        });
        api.MapGet("/events", async (HttpContext ctx) =>
        {
            var session = Session(ctx);
            if (!session.TrySubscribe()) return Results.Conflict();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(
                ctx.RequestAborted, app.Lifetime.ApplicationStopping);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            try
            {
                do
                {
                    if (session.Retired)
                    {
                        await ctx.Response.WriteAsync("event: expired\ndata: {}\n\n", cancel.Token);
                        break;
                    }
                    string data = JsonSerializer.Serialize(session.Snapshot(), Json);
                    await ctx.Response.WriteAsync($"data: {data}\n\n", cancel.Token);
                    await ctx.Response.Body.FlushAsync(cancel.Token);
                } while (await timer.WaitForNextTickAsync(cancel.Token));
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            finally { session.Unsubscribe(); }
            return Results.Empty;
        });
    }

    private static Sandbox Session(HttpContext ctx) => (Sandbox)ctx.Items[typeof(Sandbox)]!;

    private static IResult Busy(HttpContext ctx, int seconds)
    {
        ctx.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    // Local Compose targets for the standalone proxy. The sandbox never sends traffic here.
    private static void MapSamples(WebApplication app)
    {
        var clock = app.Services.GetRequiredService<TimeProvider>();
        long origin = clock.GetTimestamp();
        var budget = new RequestBudget(20);
        var samples = app.MapGroup("/api");
        samples.AddEndpointFilter((context, next) =>
        {
            lock (budget)
            {
                if (!budget.TrySpend(clock.GetElapsedTime(origin).Ticks))
                    return ValueTask.FromResult<object?>(Busy(context.HttpContext, 1));
            }
            return next(context);
        });
        samples.MapPost("/forms", () => Results.Json(new { accepted = true, persisted = false }));
        samples.MapMethods("/chat", ["GET", "POST"], async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: first\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            await Task.Delay(150, ctx.RequestAborted);
            await ctx.Response.WriteAsync("data: last\n\n", ctx.RequestAborted);
            return Results.Empty;
        });
    }
}
