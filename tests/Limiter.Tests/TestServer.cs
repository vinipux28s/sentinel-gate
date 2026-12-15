using Limiter.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Limiter.Tests;

internal sealed class TestServer(WebApplication app) : IAsyncDisposable
{
    internal string Url => app.Urls.Single();

    internal HttpClient Client() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    { BaseAddress = new Uri(Url), Timeout = TimeSpan.FromSeconds(10) };

    internal static async Task<TestServer> Upstream(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        Configure(builder);
        var app = builder.Build();
        app.Run(handler);
        return await Start(app);
    }

    internal static Task<TestServer> Sidecar(string origin, string[]? options = null, TrafficGate? gate = null,
        TimeProvider? clock = null)
    {
        var app = ProxyHost.Build([$"--Proxy:Upstream={origin}", .. options ?? []], builder =>
        {
            Configure(builder);
            if (clock != null) builder.Services.AddSingleton(clock);
            if (gate != null) builder.Services.AddSingleton(gate);
        });
        return Start(app);
    }

    internal static void Configure(WebApplicationBuilder builder)
    {
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
    }

    internal static async Task<TestServer> Start(WebApplication app)
    {
        await app.StartAsync();
        return new(app);
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await app.StopAsync(timeout.Token);
        await app.DisposeAsync();
    }
}
