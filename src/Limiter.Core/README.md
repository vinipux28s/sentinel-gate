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
{
    Console.WriteLine($"Retry in {decision.RetryAfterMs} ms");
}
else if (breaker.TryEnter(out var permit))
{
    bool completed = false;
    try
    {
        breaker.Complete(permit, failed: false, timeToFirstByte: TimeSpan.FromMilliseconds(20));
        completed = true;
    }
    catch (OperationCanceledException)
    {
        breaker.Abandon(permit);
        completed = true;
        throw;
    }
    finally
    {
        if (!completed) breaker.Abandon(permit);
    }
}
else
{
    Console.WriteLine("Circuit unavailable");
}
```

Complete each granted permit once with the actual outcome and first-byte latency.
For client cancellation or exceptions before upstream completion, call `breaker.Abandon(permit)` in a `catch` or `finally` block so half-open recovery probes return immediately; leaked probe reservations also expire automatically after `CircuitOptions.ProbeTimeout` (30 seconds by default).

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

### Limiter.Core 0.2.1 & .NET ecosystem comparison

Monotonic clock reads clamp negative deltas to zero, breaker open deadlines cap at the 46-bit payload ceiling, contended quota retries re-check idle expiration when re-sampling the clock, and `null` arguments throw `ArgumentNullException`. Failed quota updates and breaker outcome updates reuse the value returned by compare-and-swap, and the breaker compares elapsed ticks directly with its rounded deadline. The public API and exact idle expiration are unchanged, including renewal on denial. The package has no runtime dependencies.

[GitHub Actions run 51925171761](https://github.com/vinipux28s/sentinel-gate/actions/runs/51925171761) compared `v0.2.0` (`d953a34`), `v0.2.1` (`07d1318`, harness commit `171cd4e`), and standard .NET 10 packages on 4-vCPU Ubuntu 24.04 runners (.NET 10.0.16, BenchmarkDotNet 0.15.8): **Intel Xeon 6975P-C** on x64 and **ARM Neoverse-N2** on ARM64.

#### Paired progression (`v0.2.0 → v0.2.1`)

Mean ns/op across two interleaved `A-B-A-B` launches on the same VM (`0 B/op` across all `Limiter.Core` cases):

| Workload | x64 (`v0.2.0 → v0.2.1`) | ARM64 (`v0.2.0 → v0.2.1`) | Alloc |
|---|---:|---:|---:|
| GCRA admit / deny | 55.26 → 54.75 / 61.97 → 54.20 ns | 59.47 → 61.01 / 56.17 → 57.10 ns | 0 B |
| Token bucket admit / deny | 59.00 → 58.87 / 59.03 → 58.95 ns | 62.18 → 63.37 / 58.92 → 58.66 ns | 0 B |
| Sliding window admit / deny | 66.30 → 60.23 / 52.98 → 52.09 ns | 60.76 → 63.29 / 56.47 → 57.38 ns | 0 B |
| Mid-burst GCRA / TokenBucket (`3/s`, fractional) | 24.02 → 23.41 / 23.93 → 23.81 ns | 27.93 → 26.73 / 29.66 → 29.95 ns | 0 B |
| GCRA, 16 workers (4,096 keys / 1 key) | 37.97 → 36.17 / 196.50 → 217.79 ns | 51.35 → 45.97 / 315.03 → 270.51 ns | 0 B |
| Token bucket, 16 workers (4,096 keys / 1 key) | 38.78 → 36.99 / 205.48 → 226.60 ns | 52.91 → 48.53 / 308.94 → 246.98 ns | 0 B |
| Breaker admit + record (pre-measured / live clock) | 10.65 → 10.64 / 60.78 → 60.99 ns | 15.64 → 15.96 / 78.38 → 78.52 ns | 0 B |
| Breaker reject open | 32.02 → 30.45 ns | 36.91 → 35.15 ns | 0 B |

Under 16-worker single-key contention (`4×` active worker oversubscription on 4 vCPUs; `8×` on x64's 2 physical SMT cores), ARM64 improved by `14.1%–20.1%` while x64 traded `+10.3%–10.8%` on single-key CAS retry loops for the contended `LastSeen` expiration recheck (`#4`).

#### Comparison with .NET 10 libraries (`v0.2.1`)

| Library / Strategy | Path | x64 Mean | ARM64 Mean | Allocated |
|---|---|---:|---:|---:|
| **Limiter.Core 0.2.1 (`Gcra`)** | Admit / Deny | **60.15 / 53.91 ns** | **59.82 / 56.36 ns** | **0 / 0 B** |
| **Limiter.Core 0.2.1 (`TokenBucket`)** | Admit / Deny | **58.73 / 58.68 ns** | **62.86 / 57.86 ns** | **0 / 0 B** |
| **Limiter.Core 0.2.1 (`SlidingWindow`)** | Admit / Deny | **60.51 / 51.79 ns** | **62.79 / 57.58 ns** | **0 / 0 B** |
| `.NET PartitionedRateLimiter` 10.0.16 (TokenBucket) | Admit / Deny | 56.18 / 57.85 ns | 82.68 / 90.28 ns | 128 / 168 B |
| `.NET PartitionedRateLimiter` 10.0.16 (SlidingWindow) | Admit / Deny | 63.67 / 65.61 ns | 94.39 / 93.99 ns | 192 / 192 B |
| `.NET PartitionedRateLimiter` (16 threads, 4,096 keys) | Admit | 216.78 ns *(vs **39.75 ns** GCRA)* | 139.16 ns *(vs **50.83 ns** GCRA)* | 128 B *(vs **0 B**)* |
| `Polly.RateLimiting` 8.9.1 (`ExecuteOutcomeAsync`) | Admit / Deny | 135.56 / 69,126.31 ns | 445.18 / 83,990.60 ns | 160 / 37,877 B |
| `AspNetCoreRateLimit` 5.0.0 (`MemoryCache`) | Admit / Deny | 1,136.31 / 1,157.80 ns | 1,527.69 / 1,537.77 ns | 1,016 / 1,024 B |
| **Limiter.Core 0.2.1 `CircuitBreaker`** | Closed (live clock / const) / Open | **60.43 / 10.56 / 30.12 ns** | **78.79 / 14.43 / 35.68 ns** | **0 / 0 / 0 B** |
| `Polly.Core` 8.9.1 `CircuitBreaker` (`ExecuteOutcomeAsync`) | Closed (internal clock) / Open | 118.64 / 177.66 ns | 168.11 / 243.49 ns | 0 / 200 B |

`Polly.Core` samples `TimeProvider.System` internally on every closed call, so its closed row (`118.64 / 168.11 ns`) pairs with `Limiter.Core`'s live-clock path (`60.43 / 78.79 ns`). `Polly.RateLimiting` denied calls populate a full stack trace via `ExceptionUtilities.TrySetStackTrace` on `RateLimiterRejectedException` even under `ExecuteOutcomeAsync` (`~38 KB` inside BenchmarkDotNet's stack frames; `~16.5 KB` in a shallow direct caller).

Under **200,000 unique client IPs**, `Limiter.Core` sustained **3.57M req/s** on x64 (**2.39M req/s** on ARM64) with **0 B/op** and a fixed **4.35 MiB** retained heap, whereas `.NET PartitionedRateLimiter` ran at `1.13M / 1.08M req/s`, allocated `648 B/op`, and retained **47.0–47.7 MiB** (`AspNetCoreRateLimit` retained `10.36 MiB` after 50,000 IPs at `1,091 B/op`). In HTTP sidecar load testing (`oha`, 32 connections), `Limiter.Proxy 0.2.1` forwarded `58,374 req/s` on x64 (`28,259 req/s` on ARM64) vs `55,701 req/s` (`24,813 req/s` on ARM64) for `Yarp.ReverseProxy 2.3.0 + UseRateLimiter`, with lower `P50`/`P95`/`P99` latencies at 1,000 req/s.

[Full 0.2.1 paired & ecosystem reports](https://gitlab.com/vinipux28/sentinel-gate/-/tree/main/docs/benchmarks/0.2.1/) · [Version roadmap](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/docs/ROADMAP.md)

### 0.2.0 memory and allocations

At the default capacity of 65,536 keys, slots and bucket heads use 4.25 MiB per limiter before object overhead. The memory profile measured 4.33 MiB of live managed memory for the process after two million distinct IPs. The second million calls allocated 0 B.

BenchmarkDotNet measured **0 B/op** after warmup for GCRA with one hot key, uniform traffic with 0%, 50% or 100% denials, and churn at all three tested capacities.

[Benchmark details](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#benchmarks) ·
[Source](https://gitlab.com/vinipux28/sentinel-gate) ·
[Start Docker Compose](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#quick-start) ·
[Live demo](https://sentinel-gate.oleksandr-vinichenko.com/)
