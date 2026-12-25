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

The default since 0.2.0 is 64 shards × 1,024 slots (65,536 keys). Per limiter, preallocated slots and bucket heads total 4.25 MiB before object overhead, up from 1.0625 MiB. To retain the old sizing, set `MaxKeysPerShard = 256` with 64 shards. If you override only the shard count, the slots per shard still quadruple.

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

### Limiter.Core 0.2.1

Monotonic clock reads clamp negative deltas to zero, breaker open deadlines cap at the 46-bit payload ceiling, contended quota retries re-check idle expiration when re-sampling the clock, and `null` arguments throw `ArgumentNullException`. Failed quota updates and breaker outcome updates reuse the value returned by compare-and-swap, and the breaker compares elapsed ticks directly with its rounded deadline. The public API and exact idle expiration are unchanged, including renewal on denial. The package has no runtime dependencies.

[CI run 51628704501](https://github.com/vinipux28s/sentinel-gate/actions/runs/51628704501) compared v0.2.0 with `2370d46fa4115c35f21a840edbd4e4110e314dc7` on Ubuntu 24.04.5, .NET 10.0.16 and BenchmarkDotNet 0.15.8. Each runner had 4 vCPUs. The x64 host reported AMD EPYC 7763 64-Core Processor and ARM64 reported Neoverse-V3.

#### Core decisions

Mean ns/op across two runs per build. Each cell shows v0.2.0 → candidate. The contention rows divide batch time by operations across 16 workers sharing one key.

| Workload | x64 | ARM64 |
|---|---:|---:|
| GCRA admit | 55.30 → 55.98 | 59.08 → 62.16 |
| GCRA deny | 53.89 → 54.06 | 56.55 → 53.32 |
| Token bucket admit | 57.85 → 58.25 | 68.36 → 62.80 |
| Token bucket deny | 58.01 → 58.09 | 67.30 → 56.08 |
| Sliding window admit | 56.23 → 62.93 | 61.89 → 61.36 |
| Sliding window deny | 53.44 → 53.03 | 56.16 → 54.84 |
| GCRA, 16 workers | 131.47 → 131.05 | 313.82 → 260.25 |
| Token bucket, 16 workers | 135.38 → 143.73 | 312.55 → 299.39 |
| Sliding window, 16 workers | 151.65 → 141.70 | 295.84 → 299.28 |
| Breaker admit and record | 9.42 → 9.20 | 17.17 → 17.31 |
| Breaker reject open | 38.63 → 36.67 | 38.03 → 35.86 |

These cases measured **0 B/op**. The .NET token bucket measured 40 B/op on denial. It handles a preselected bucket without the keyed lookup.

ARM64 GCRA admission averaged 5.2% slower without contention and 17.1% faster with 16 workers. Candidate admission varied by 6.13 ns between runs. On x64 the 16-worker GCRA difference was only −0.3%. Open rejection reads a monotonic clock to check the recovery deadline. A normal closed outcome below the trip threshold skips that read. The timings include the whole operation and cannot isolate clock latency.

#### Returning clients under churn

Each new IP alternates with a visit from a pool of 8,192 returning clients. With time frozen and one permit per client, an admitted return counts as a quota reset. Both sizes use the candidate build.

| Runner | Slots | Return hit fraction | Active evictions | Quota resets | Requests/s |
|---|---:|---:|---:|---:|---:|
| x64 | 16384 | 0.410175 | 408571 | 154619 | 5698491 |
| x64 | 65536 | 0.945889 | 218985 | 14185 | 8037751 |
| ARM64 | 16384 | 0.447182 | 398870 | 144918 | 6203065 |
| ARM64 | 65536 | 0.945370 | 219121 | 14321 | 7317624 |

The larger table retained about 94.5% of returning visits. Resets fell by roughly a factor of ten and throughput rose about 41% on x64 and 18% on ARM64 in this replay.

#### HTTP load

One CPU ran `oha` with 32 connections. The other three ran Kestrel and the proxy where applicable. Percentiles are milliseconds at 1,000 requests/s with latency correction. A separate unpaced run measured saturation throughput.

| Runner | Mode | P50 | P95 | P99 | Saturation requests/s |
|---|---|---:|---:|---:|---:|
| x64 | Direct Kestrel | 0.136 | 0.206 | 0.26 | 47940 |
| x64 | In-process | 0.129 | 0.165 | 0.21 | 47140 |
| x64 | Sidecar admit | 0.314 | 0.507 | 1.061 | 26244 |
| x64 | Sidecar 429 | 0.132 | 0.202 | 0.293 | 46991 |
| ARM64 | Direct Kestrel | 0.051 | 0.073 | 0.119 | 150576 |
| ARM64 | In-process | 0.049 | 0.057 | 0.072 | 147000 |
| ARM64 | Sidecar admit | 0.117 | 0.213 | 0.342 | 64142 |
| ARM64 | Sidecar 429 | 0.051 | 0.073 | 0.097 | 153914 |

In-process saturation throughput was about 2% below direct Kestrel on both runners. The 429 path ends at the proxy without forwarding upstream.

[Full results and assembly audit](https://gitlab.com/vinipux28/sentinel-gate/-/tree/main/docs/benchmarks/0.3.0/)

### 0.2.0 memory and allocations

At the default capacity of 65,536 keys, slots and bucket heads use 4.25 MiB per limiter before object overhead. The memory profile measured 4.33 MiB of live managed memory for the process after two million distinct IPs. The second million calls allocated 0 B.

BenchmarkDotNet measured **0 B/op** after warmup for GCRA with one hot key, uniform traffic with 0%, 50% or 100% denials, and churn at all three tested capacities.

[Benchmark details](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#benchmarks) ·
[Source](https://gitlab.com/vinipux28/sentinel-gate) ·
[Start Docker Compose](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#quick-start) ·
[Live demo](https://sentinel-gate.oleksandr-vinichenko.com/)
