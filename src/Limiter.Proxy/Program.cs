using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Limiter.Proxy;

public static class ProxyHost
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--healthcheck") return await CheckHealthAsync(args);
        await using var app = Build(args);
        await app.RunAsync();
        return 0;
    }

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var settings = builder.Configuration.GetSection("Proxy").Get<ProxySettings>() ?? new();
        var metricsAllowedNetworks = ClientIdentity.ParseNetworks(settings.MetricsAllowedNetworks);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = settings.MaxRequestBodyBytes;
        });
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
        builder.Services.AddSingleton(settings);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<Sidecar>();
        builder.Services.TryAddSingleton(sp => TrafficGate.Create(settings, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<TrafficGate>>()));
        var app = builder.Build();
        var sidecar = app.Services.GetRequiredService<Sidecar>();
        var gate = app.Services.GetRequiredService<TrafficGate>();
        IHostApplicationLifetime lifetime = app.Lifetime;
        lifetime.ApplicationStopping.Register(() => app.Logger.LogInformation("Draining upstream requests"));

        app.Map("/healthz", (HttpContext context) =>
        {
            if (!IsGetOrHead(context.Request.Method)) return MethodNotAllowed(context);
            if (lifetime.ApplicationStopping.IsCancellationRequested)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                return Results.Ok();
            }
            return Results.Ok(new { status = "ok" });
        });
        app.Map("/metrics", (HttpContext context) =>
        {
            if (!ClientIdentity.IsPeerAllowed(metricsAllowedNetworks, context.Connection.RemoteIpAddress))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!IsGetOrHead(context.Request.Method)) return MethodNotAllowed(context);
            if (HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                return Results.Ok();
            }
            return Results.Json(gate.Snapshot());
        });
        app.Map("/{**path}", (HttpContext context) => sidecar.ForwardAsync(context, gate));
        return app;
    }

    private static bool IsGetOrHead(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method);

    private static IResult MethodNotAllowed(HttpContext context)
    {
        context.Response.Headers.Allow = "GET, HEAD";
        return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
    }

    // Also used by the demo container. No shell or curl required in the runtime image.
    public static Task<int> CheckHealthAsync() => CheckHealthAsync([]);

    public static async Task<int> CheckHealthAsync(string[] args)
    {
        try
        {
            Uri target = ResolveHealthUri(args, Environment.GetEnvironmentVariable);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var response = await client.GetAsync(target);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return 1;
        }
    }

    internal static Uri ResolveHealthUri(string[]? args, Func<string, string?> getEnv)
    {
        string? configured = FindUrlsArg(args) ??
            NonEmpty(getEnv("ASPNETCORE_URLS")) ??
            NonEmpty(getEnv("DOTNET_URLS"));
        if (configured is not null && TryParseBindUrl(configured, out Uri? bound))
            return bound;

        string? ports = NonEmpty(getEnv("ASPNETCORE_HTTP_PORTS"));
        if (ports is not null)
        {
            foreach (string entry in ports.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (ushort.TryParse(entry, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) && port > 0)
                    return new Uri($"http://127.0.0.1:{port}/healthz");
            }
        }

        return new Uri("http://127.0.0.1:8080/healthz");
    }

    private static string? FindUrlsArg(string[]? args)
    {
        if (args is null) return null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--urls", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return NonEmpty(args[i + 1]);
            if (arg.StartsWith("--urls=", StringComparison.OrdinalIgnoreCase))
                return NonEmpty(arg["--urls=".Length..]);
        }
        return null;
    }

    private static bool TryParseBindUrl(string urls, out Uri bound)
    {
        Uri? fallback = null;
        foreach (string raw in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate = NormalizeWildcardHost(raw);
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) ||
                uri.Scheme is not ("http" or "https")) continue;
            string basePath = uri.AbsolutePath.TrimEnd('/');
            var health = new UriBuilder(uri) { Path = basePath + "/healthz", Query = "", Fragment = "" }.Uri;
            if (uri.Scheme == "http")
            {
                bound = health;
                return true;
            }
            fallback ??= health;
        }
        bound = fallback!;
        return fallback is not null;
    }

    private static string NormalizeWildcardHost(string url)
    {
        int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return url;
        int hostStart = schemeEnd + 3;
        int rest = url.AsSpan(hostStart).IndexOfAny([':', '/']);
        ReadOnlySpan<char> host = rest < 0 ? url.AsSpan(hostStart) : url.AsSpan(hostStart, rest);
        if (host is "+" or "*" or "0.0.0.0" or "[::]")
            return string.Concat(url.AsSpan(0, hostStart), "127.0.0.1", rest < 0 ? "" : url.AsSpan(hostStart + rest));
        return url;
    }

    private static string? NonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
