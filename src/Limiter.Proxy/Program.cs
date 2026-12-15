using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Limiter.Proxy;

public static class ProxyHost
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--healthcheck"]) return await CheckHealthAsync();
        await using var app = Build(args);
        await app.RunAsync();
        return 0;
    }

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var settings = builder.Configuration.GetSection("Proxy").Get<ProxySettings>() ?? new();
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

        app.MapGet("/healthz", () => lifetime.ApplicationStopping.IsCancellationRequested
            ? Results.StatusCode(503) : Results.Ok(new { status = "ok" }));
        app.MapGet("/metrics", () => Results.Json(gate.Snapshot()));
        app.Map("/{**path}", (HttpContext context) => sidecar.ForwardAsync(context, gate));
        return app;
    }

    // Also used by the demo container. No shell or curl required in the runtime image.
    public static async Task<int> CheckHealthAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var response = await client.GetAsync("http://127.0.0.1:8080/healthz");
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return 1;
        }
    }
}
