# Limiter.Core

Limit requests per client with GCRA, a token bucket, or a sliding window.
Use a circuit breaker to pause calls to a failing or slow upstream.
The .NET 10 library keeps bounded state in memory and has no runtime package dependencies.

```sh
dotnet add package Limiter.Core
```

Reuse the limiter across requests and the breaker across calls to the same upstream.
This console example simulates a successful call.

```csharp
using Limiter.Core;

var limiter = new RateLimiter(new RateLimitOptions { Limit = 10, Period = TimeSpan.FromSeconds(1) });
var breaker = new CircuitBreaker(new CircuitOptions());
var decision = limiter.TryAcquire(ClientKey.FromAddress(System.Net.IPAddress.Loopback));
if (!decision.IsAllowed)
    Console.WriteLine($"Retry in {decision.RetryAfterMs} ms");
else if (breaker.TryEnter(out var permit))
    breaker.Complete(permit, failed: false, timeToFirstByte: TimeSpan.FromMilliseconds(20));
else
    Console.WriteLine("Circuit unavailable");
```

Complete each granted permit once with the actual outcome and first-byte latency.
For client cancellation, call `breaker.Abandon(permit)` instead.

## Production deployment

- **In-process** — Register one limiter per policy in a .NET service. Use application context such as an authenticated tenant ID when clients share an IP.
- **Sidecar** — Put the proxy in front of a legacy or non-.NET upstream for process isolation. Restrict direct access to the upstream.
- **Hybrid** — Shed bursts locally, then enforce a shared quota in a separate distributed store. Each replica maintains independent counters, so local admission alone cannot enforce a fleet-wide limit.

The default in 0.2.0 is 64 shards × 1,024 slots (65,536 keys). Per limiter, preallocated slots and bucket heads total 4.25 MiB before object overhead, up from 1.0625 MiB. To retain the old sizing, set `MaxKeysPerShard = 256` with 64 shards. If you override only the shard count, the slots per shard still quadruple.

Allow headroom above the number of distinct clients seen during the idle timeout. A full shard can evict a live key while others have space. Eviction or expiration resets quota. Every attempt, including a denial, renews activity. Sample `ActiveKeys` for telemetry only because it scans resident slots.

### ASP.NET Core

In a .NET 10 web project referencing Limiter.Core, this endpoint allows a burst of ten requests per IP and restores one permit every six seconds. Behind a reverse proxy, configure forwarded headers from trusted peers before reading the client IP.

```csharp
using Limiter.Core;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(new RateLimiter(new RateLimitOptions
{
    Limit = 10,
    Period = TimeSpan.FromMinutes(1)
}));

var app = builder.Build();
app.MapGet("/", (HttpContext context, RateLimiter limiter) =>
{
    var ip = context.Connection.RemoteIpAddress;
    if (ip is null) return Results.BadRequest();

    var decision = limiter.TryAcquire(ClientKey.FromAddress(ip));
    if (decision.IsAllowed) return Results.Ok();

    context.Response.Headers.RetryAfter =
        ((decision.RetryAfterMs + 999) / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);
    return Results.StatusCode(StatusCodes.Status429TooManyRequests);
});
app.Run();
```

### 0.2.0 memory and allocations

At the default capacity of 65,536 keys, slots and bucket heads use 4.25 MiB per limiter before object overhead. The memory profile measured 4.33 MiB of live managed memory for the process after two million distinct IPs. The second million calls allocated 0 B.

BenchmarkDotNet measured **0 B/op** after warmup for GCRA with one hot key, uniform traffic with 0%, 50% or 100% denials, and churn at all three tested capacities.

[Benchmark details](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#benchmarks) ·
[Source](https://gitlab.com/vinipux28/sentinel-gate) ·
[Start Docker Compose](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#quick-start) ·
[Live demo](https://sentinel-gate.oleksandr-vinichenko.com/)
