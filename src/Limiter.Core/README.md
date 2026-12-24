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

### 0.2.0 capacity and performance

BenchmarkDotNet 0.15.8 on an Intel Core i5-1235U with .NET 10.0.15, 24 December 2026. Each cell averages two run means. Hot-key results are elapsed batch time per operation across workers. Uniform traffic cycles through 4,096 IPs with separate fast and exhausted policies for the mixed case. All cases measured 0 B/op after warmup.

| GCRA workload | 0.1.0 core | 0.2.0 candidate |
| --- | ---: | ---: |
| One key, 1 worker | 66.93 ns | 66.46 ns |
| One key, 4 workers | 221.54 ns | 253.87 ns |
| One key, 16 workers | 297.96 ns | 425.85 ns |
| One key, 64 workers | 371.33 ns | 430.87 ns |
| Uniform, admitted | 82.67 ns | 88.85 ns |
| Uniform, 50% denied | 92.37 ns | 86.35 ns |
| Uniform, denied | 83.86 ns | 95.32 ns |
| Million new IPs, 16,384 slots | 134.30 ms | 196.05 ms |
| Million new IPs, 65,536 slots | 178.15 ms | 214.70 ms |
| Million new IPs, 131,072 slots | 195.55 ms | 290.95 ms |

The resident tests use each version’s default. Churn fixes the same capacity in both builds. Even those identical workloads varied substantially on this shared laptop. The candidate was slower in several cases, but the timing variation prevents attributing the differences to capacity alone.

[Benchmark details](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#benchmarks) ·
[Source](https://gitlab.com/vinipux28/sentinel-gate) ·
[Start Docker Compose](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#quick-start) ·
[Live demo](https://sentinel-gate.oleksandr-vinichenko.com/)
