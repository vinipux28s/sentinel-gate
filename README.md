# Sentinel Gate

[Try the live sandbox](https://sentinel-gate.oleksandr-vinichenko.com/) · [Version roadmap](docs/ROADMAP.md)

A .NET 10 rate limiter and circuit breaker for streaming HTTP APIs. Run it beside your service, or use [Limiter.Core](src/Limiter.Core) on its own. A steady-state core decision allocates **0 B** in the [measured workloads](#benchmarks). HTTP forwarding, diagnostics and the browser demo allocate separately.

## Quick start

From the repository root, with Docker Compose installed, run

```sh
docker compose up --build --wait
```

Open [the live sandbox](http://127.0.0.1:9081/) and choose **Send 10 requests**. At the default settings, five can pass immediately. Select a response row to inspect the rate headers. Try **Spike** with **1.5s TTFB**, then switch to **Healthy** and watch the next eligible recovery probe.

The standalone sidecar listens on [port 9080](http://127.0.0.1:9080/healthz). Compose points it at two local sample endpoints. They share a separate ceiling of 20 calls/s and persist no data.

```sh
curl -iN http://127.0.0.1:9080/api/chat
curl -i -H 'Content-Type: application/json' -d '{"message":"hello"}' http://127.0.0.1:9080/api/forms
curl -sS http://127.0.0.1:9080/metrics
docker compose down
```

![The live sandbox after a traffic spike, with real HTTP responses below the chart](docs/sandbox.png)

## Why build this?

A busy chat endpoint needs to limit repeated requests from the same client, stay within a predictable memory budget as new addresses arrive and recover without sending a crowd of simultaneous probes. A 15-second stream can still have an excellent first-byte time. Sentinel Gate makes each of those decisions explicit and testable.

- **[Core](src/Limiter.Core)** has no package references. It owns the per-key state, the bounded store and the breaker. The decision path uses compare-and-swap (CAS) on preallocated slots.
- **[Proxy](src/Limiter.Proxy)** uses Kestrel and a pooled `SocketsHttpHandler`. It maintains one breaker per upstream process and one quota per client IP.
- **[Demo](src/Limiter.Demo)** gives each visitor an isolated policy, a real HTTP probe, a bounded in-process traffic generator and five telemetry updates per second.

```text
Internet → Caddy (TLS)
             ├─ main site ────────────────────→ existing application
             ├─ /api/chat, /api/forms ───────→ Limiter.Proxy → API origin
             └─ lab subdomain ───────────────→ Limiter.Demo
                                                ├─ HTTP probe → Limiter.Proxy handler → loopback Kestrel
                                                ├─ generated calls → same session's Core policy
                                                └─ event stream → dashboard
```

### Use the library

Reference `src/Limiter.Core/Limiter.Core.csproj` and reuse the instances across calls.

```csharp
using Limiter.Core;

var limiter = new RateLimiter(new RateLimitOptions
{
    Algorithm = RateAlgorithm.Gcra,
    Limit = 10,
    Period = TimeSpan.FromSeconds(1),
    Burst = 3,
    ShardCount = 64,
    MaxKeysPerShard = 1024,
    IdleTimeout = TimeSpan.FromMinutes(2)
}, TimeProvider.System);

RateLimitDecision decision = limiter.TryAcquire(ClientKey.FromIPv4(0xc0000201));
```

`ClientKey.FromAddress(ip)` keeps all 128 bits and normalizes IPv4 and IPv4-mapped IPv6 to the same identity. The hash selects a shard and chain. Collisions still compare the complete identity.

### Rate and recovery semantics

| Policy | Atomic state per key | Decision |
| --- | --- | --- |
| GCRA | One 64-bit theoretical arrival time | Admit when outstanding debt is at most `(burst − 1) × interval`, then advance the schedule. |
| Token bucket | 48-bit refill anchor and 16-bit whole balance | Carry fractional credit until the bucket saturates. An idle client cannot stockpile more than its burst. |
| Sliding window | 32-bit window index and two 16-bit counts | Weight the previous count by the fraction of the current window still to come. Include the incoming request in the limit check. |

Time comes from `TimeProvider.GetTimestamp()` and `GetElapsedTime()`. GCRA and the token bucket reduce `period / limit` to integer units to avoid drift at rates like 3/s. The token clock wraps modulo 2⁴⁸. Startup rejects an idle timeout that could make the elapsed credit ambiguous. The sliding counter approximates a rolling window and has no separate burst setting.

**Memory and concurrency.** Each shard has a fixed array of 64-byte slots and preallocated bucket heads. Existing keys use lock-free pinning and CAS, including under contention. A shard-local writer lock serializes cold inserts, expiration and replacement. A writer must reserve an unpinned slot before reuse. An expiry scan runs when the oldest possible deadline has passed. Otherwise a clock hand gives recently hit entries a second chance. The default 64 × 1,024 table holds 65,536 identities. A crowded shard can evict a live key even if other shards have space. An evicted or expired key starts fresh, so size the table for the working set and allow enough idle time for normal refill.

**Circuit breaker.** A single 64-bit CAS word holds the phase, a generation tag and the phase-specific data. Each permit also carries the full 64-bit generation so old responses stay isolated after the tag wraps. In Closed, two bitmaps form a ring of up to 20 outcomes. The breaker opens when either the error percentage or slow-call percentage reaches its threshold after the minimum volume. After the cooldown, one CAS changes Open to HalfOpen and reserves the first probe. All configured probes must succeed quickly to close. A failed or slow probe reopens the circuit. A canceled probe returns its slot. Late completions from a prior generation are ignored. When using the breaker directly, complete or abandon each granted permit exactly once.

## Benchmarks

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

[Full results and assembly audit](docs/benchmarks/0.3.0/)

### 0.2.0 memory and allocations

At the default capacity of 65,536 keys, slots and bucket heads use 4.25 MiB per limiter before object overhead. The memory profile measured 4.33 MiB of live managed memory for the process after two million distinct IPs. The second million calls allocated 0 B.

BenchmarkDotNet measured **0 B/op** after warmup for GCRA with one hot key, uniform traffic with 0%, 50% or 100% denials, and churn at all three tested capacities.

### Historical 0.1.0 benchmarks

Measured locally on 16 December 2026 (Europe/Sofia), with BenchmarkDotNet 0.15.8, .NET SDK 10.0.404, runtime 10.0.15, x64 RyuJIT and workstation GC. The host ran Fedora 45 on an Intel Core i5-1235U with 10 physical cores and 12 logical CPUs. These are process-local engine measurements. They exclude HTTP, TLS and application work.

The [CSV exports](docs/benchmarks) retain the original measurements. In the tables below, `-` in Allocated means no measured allocation. The [raw GC counts](docs/benchmarks/Allocations.csv) show zero allocated bytes before per-operation rounding for all custom methods. Error is half the 99.9% confidence interval. This was a shared laptop with variable clocks, so use the error columns when comparing close results.

### Resident-key decisions

BenchmarkDotNet used five warmup and twelve measurement iterations. Every benchmark checks that the decision matches the requested path. `Denied = False` uses a high, nonbinding rate of 65,535 requests/ms. The rejection setup spends its one permit before measurement. The framework comparison uses a single preselected bucket with extra capacity for timer jitter on the admitted path. The dictionary baseline uses a locked fixed-window counter with no bounded eviction.

| Method               | Denied | Mean     | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|--------------------- |------- |---------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| Gcra                 | False  | 75.72 ns | 20.380 ns | 15.911 ns |  1.05 |    0.33 |      - |         - |          NA |
| TokenBucket          | False  | 49.02 ns |  2.955 ns |  1.954 ns |  0.68 |    0.17 |      - |         - |          NA |
| SlidingWindow        | False  | 63.81 ns | 15.701 ns | 11.353 ns |  0.88 |    0.26 |      - |         - |          NA |
| FrameworkTokenBucket | False  | 27.58 ns |  2.451 ns |  1.914 ns |  0.38 |    0.10 |      - |         - |          NA |
| LockedDictionary     | False  | 60.40 ns | 13.298 ns | 10.382 ns |  0.84 |    0.25 |      - |         - |          NA |
|                      |        |          |           |           |       |         |        |           |             |
| Gcra                 | True   | 51.57 ns |  8.367 ns |  6.533 ns |  1.01 |    0.17 |      - |         - |          NA |
| TokenBucket          | True   | 60.91 ns | 19.145 ns | 13.843 ns |  1.20 |    0.30 |      - |         - |          NA |
| SlidingWindow        | True   | 51.03 ns | 10.959 ns |  8.556 ns |  1.00 |    0.20 |      - |         - |          NA |
| FrameworkTokenBucket | True   | 23.86 ns |  1.504 ns |  1.087 ns |  0.47 |    0.06 | 0.0063 |      40 B |          NA |
| LockedDictionary     | True   | 68.48 ns |  7.036 ns |  5.493 ns |  1.35 |    0.19 |      - |         - |          NA |

The built-in .NET token bucket was fastest on both paths. It avoids per-call key hashing and pinning, and uses timer-based replenishment. The custom engines also calculate remaining capacity, retry and full-reset delays. On rejection the framework allocated **40 B** per attempt. The locked dictionary was competitive on a single key. This result alone says little about its behavior with multiple writers or unbounded key growth.

### Circuit breaker

The closed case includes admission and recording one healthy outcome. The open case checks the recovery deadline and rejects the call.

| Method         | Mean     | Error    | StdDev   | Allocated |
|--------------- |---------:|---------:|---------:|----------:|
| AdmitAndRecord | 11.72 ns | 0.972 ns | 0.759 ns |         - |
| RejectOpen     | 23.02 ns | 1.405 ns | 1.097 ns |         - |

### Contention scaling

Each invocation coordinates persistent worker threads over 262,144 permitted calls. `Uniform = False` targets one key. `True` cycles through a permutation of 4,096 identities per worker with different offsets. Three warmups precede ten measurement iterations. Each reported nanosecond value is elapsed batch time divided by total decisions across all workers. The table converts that to aggregate millions of decisions per second using `1,000 / mean_ns`.

| Algorithm | Keys | 1 thread | 4 threads | 16 threads | 64 threads |
| --- | --- | ---: | ---: | ---: | ---: |
| Gcra | One | 16.48 | 4.30 | 2.42 | 2.99 |
| Gcra | 4,096 | 18.44 | 27.89 | 34.98 | 37.94 |
| TokenBucket | One | 19.63 | 4.66 | 3.13 | 2.75 |
| TokenBucket | 4,096 | 18.32 | 28.55 | 39.08 | 37.33 |
| SlidingWindow | One | 18.74 | 4.81 | 2.71 | 2.94 |
| SlidingWindow | 4,096 | 17.41 | 27.84 | 36.46 | 33.42 |

Many threads updating one key compete for the same cache line and retry the same CAS. Uniform keys spread writes across the store. At 64 workers the host is oversubscribed, so these results include scheduler and synchronization costs.

<details>
<summary>BenchmarkDotNet contention measurements</summary>

| Method  | Algorithm     | Threads | Uniform | Mean      | Error     | StdDev    | Allocated |
|-------- |-------------- |-------- |-------- |----------:|----------:|----------:|----------:|
| Acquire | Gcra          | 1       | False   |  60.68 ns | 18.414 ns | 12.180 ns |         - |
| Acquire | Gcra          | 1       | True    |  54.23 ns |  3.433 ns |  2.043 ns |         - |
| Acquire | Gcra          | 4       | False   | 232.46 ns | 17.189 ns | 10.229 ns |         - |
| Acquire | Gcra          | 4       | True    |  35.86 ns |  3.103 ns |  2.052 ns |         - |
| Acquire | Gcra          | 16      | False   | 413.36 ns | 23.793 ns | 15.738 ns |         - |
| Acquire | Gcra          | 16      | True    |  28.59 ns |  8.305 ns |  4.344 ns |         - |
| Acquire | Gcra          | 64      | False   | 334.54 ns |  8.870 ns |  5.867 ns |         - |
| Acquire | Gcra          | 64      | True    |  26.36 ns |  2.056 ns |  1.224 ns |         - |
| Acquire | TokenBucket   | 1       | False   |  50.95 ns |  0.749 ns |  0.446 ns |         - |
| Acquire | TokenBucket   | 1       | True    |  54.59 ns |  0.651 ns |  0.387 ns |         - |
| Acquire | TokenBucket   | 4       | False   | 214.46 ns |  8.404 ns |  5.559 ns |         - |
| Acquire | TokenBucket   | 4       | True    |  35.03 ns |  1.817 ns |  1.081 ns |         - |
| Acquire | TokenBucket   | 16      | False   | 319.91 ns | 25.783 ns | 17.054 ns |         - |
| Acquire | TokenBucket   | 16      | True    |  25.59 ns |  1.499 ns |  0.892 ns |         - |
| Acquire | TokenBucket   | 64      | False   | 363.32 ns | 10.343 ns |  6.841 ns |         - |
| Acquire | TokenBucket   | 64      | True    |  26.79 ns |  1.573 ns |  0.936 ns |         - |
| Acquire | SlidingWindow | 1       | False   |  53.37 ns |  1.864 ns |  1.233 ns |         - |
| Acquire | SlidingWindow | 1       | True    |  57.44 ns |  2.870 ns |  1.708 ns |         - |
| Acquire | SlidingWindow | 4       | False   | 207.81 ns |  9.572 ns |  6.331 ns |         - |
| Acquire | SlidingWindow | 4       | True    |  35.92 ns |  3.203 ns |  1.906 ns |         - |
| Acquire | SlidingWindow | 16      | False   | 369.06 ns | 11.333 ns |  7.496 ns |         - |
| Acquire | SlidingWindow | 16      | True    |  27.43 ns |  1.857 ns |  1.105 ns |         - |
| Acquire | SlidingWindow | 64      | False   | 340.63 ns | 31.637 ns | 20.926 ns |         - |
| Acquire | SlidingWindow | 64      | True    |  29.92 ns |  3.672 ns |  2.429 ns |         - |

</details>

### One million unique IPs

One operation below is the whole million-key pass through GCRA. A reversible mixer permutes 32-bit IPs without duplicates. The test exercises cold insertion and eviction rather than string parsing.

| Method           | Mean     | Error    | StdDev   | Allocated |
|----------------- |---------:|---------:|---------:|----------:|
| MillionUniqueIps | 151.9 ms | 29.81 ms | 19.72 ms |         - |

A [separate memory run](docs/benchmarks/ResidentMemory.csv) warmed the store with one million IPs, then sampled a further million every 100,000 calls. The managed column is live memory after a full collection. RSS includes runtime and native pages. The loop allocated 0 B during all ten batches.

| Additional IPs | Resident keys | Managed bytes | RSS bytes |
| ---: | ---: | ---: | ---: |
| 0 | 16,384 | 1,195,328 | 38,125,568 |
| 100,000 | 16,384 | 1,197,344 | 38,195,200 |
| 500,000 | 16,384 | 1,197,344 | 38,203,392 |
| 1,000,000 | 16,384 | 1,197,344 | 38,203,392 |

The cap bounds key storage. It does not impose a memory limit on connections, other applications, or the runtime.

### Reproduce

Install the .NET 10 SDK. Run the benchmarks outside a debugger on an otherwise idle machine. Build and test from the solution root.

```sh
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
dotnet run -c Release --no-build --project benchmarks/Limiter.Benchmarks -- --filter '*Focused*'
dotnet run -c Release --no-build --project benchmarks/Limiter.Benchmarks -- --profile 65536
```

The memory profile accepts 16384 (the historical default when omitted), 65536 or 131072. Use `--filter '*HotPath*'` to select one group. Reports go to `BenchmarkDotNet.Artifacts/results`. Tests cover exact timing with a manual clock, rollover, allocations, 64 concurrent workers, live Kestrel streaming, cancellation, forwarded headers, fail-open behavior, isolation, server caps and SSE.

## ADR 001 — Single-node CAS or Redis with Lua

**Decision.** Keep state in each sidecar. A keyed decision stays in process, usually in the tens of nanoseconds in the workloads above. There is no storage network round trip, and loss of a cache service cannot interrupt local enforcement.

**Cost.** Each replica enforces its own budget. A client visiting four replicas can receive up to four independent bursts. Restarts, expiry and eviction lose history. Sticky routing can reduce divergence, but cannot provide a global quota or a cluster-wide recovery probe.

**When to change.** A contractual global limit, coordinated tenant fairness or an unacceptable rate of active-key eviction would justify the network and operational cost of a shared store. An atomic Redis Lua script could update a key, apply expiry and return the fields of `RateLimitDecision` in one round trip. Use a consistent server-side time source for that design. `IRateLimiter` isolates the current policy boundary. A remote implementation should add a cancellation-aware async counterpart and adapt the gateway to await it. Blocking on Redis inside the synchronous hot path would waste Kestrel threads. This repository implements only the local design.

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

### Public sandbox

Only pushes to `main` build and push the `demo` target as `$CI_REGISTRY_IMAGE/web:main` and deploy it to [the public sandbox](https://sentinel-gate.oleksandr-vinichenko.com/). The package job needs a Docker-in-Docker runner with TLS certificate sharing. Protect `main` and set protected GitLab variables `SERVER_HOST`, `SERVER_USER` and `SSH_PRIVATE_KEY` (File type, ending in a newline) for the `production` environment.

Point the domain at the server. The SSH user needs Docker Compose access, and Caddy must watch labels on the external `shared-network`. [The deploy script](deploy/main.sh) checks DNS, copies [production Compose](deploy/docker-compose.yml) to `~/apps/sentinel-gate/main`, starts `sentinel-gate-main` and verifies HTTPS. The root Compose file remains for local development.

### Standalone proxy

Build the standalone image and replace the example origin with an HTTP(S) authority reachable **from the container**. No path, query, credentials or fragment is allowed. The image defaults to the proxy target. The demo is a separate build target.

```sh
docker build --target proxy -t sentinel-gate:local .
docker run --rm --name sentinel-proxy --stop-timeout 35 \
  --read-only --cap-drop=ALL --security-opt=no-new-privileges \
  --tmpfs /tmp:size=16m,noexec,nosuid \
  -p 127.0.0.1:9080:8080 \
  -e Proxy__Upstream=http://api.internal:9000 \
  -e Proxy__Rate__Limit=20 -e Proxy__Rate__Burst=5 \
  sentinel-gate:local
```

1. Configure the API origin and protect it from direct public access. Use one process per independent origin or failure domain. Chat and forms in the example share an API and a breaker.
2. Start from [deploy/Caddyfile.example](deploy/Caddyfile.example). Replace both domains and the main site's port. Caddy terminates TLS and forwards only the two protected API paths to the sidecar. Keep `/healthz` and `/metrics` on the internal network. Caddy [flushes SSE and responses of unknown length](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy#streaming) automatically.
3. Identify the actual TCP peer visible to Kestrel. For Caddy connecting over loopback to a native sidecar, set `Proxy__TrustedProxies__0=127.0.0.1`. A Docker bridge may expose a different peer. Add only known proxy addresses or CIDRs, using indexes `__0`, `__1`, etc. Restrict access to those proxies. Validate with two real client addresses before relying on IP quotas.
4. Send SIGTERM for shutdown. Kestrel drains active requests with a 30-second host timeout. Both images run as a non-root user and execute their own `--healthcheck` against internal port 8080. [GitLab CI](.gitlab-ci.yml) builds and tests Release and validates both images with [rootless BuildKit](https://docs.gitlab.com/ci/docker/using_buildkit/). Self-hosted runners need user namespace support.

### Settings

Settings bind once from the `Proxy` configuration section. Use environment variables as above. Times are `TimeSpan` values such as `00:00:00.800`. These are the standalone defaults.

| Environment variable after `Proxy__` | Default | Meaning |
| --- | --- | --- |
| `Upstream` | `http://127.0.0.1:9000` | Fixed origin, original path and query preserved |
| `TrustedProxies__0` | Unset | Empty list ignores client-supplied forwarding headers |
| `FailOpen` | `true` | Log internal policy exceptions and forward once. Set to `false` to return 503 on admission errors. |
| `ConnectTimeout` / `FirstByteTimeout` | 3 s / 30 s | Connect deadline and total deadline through the first response byte |
| `StreamIdleTimeout` / `ConnectionLifetime` | 60 s / 5 min | Per-read timeout and pooled connection lifetime |
| `MaxConnections` / `MaxRequestBodyBytes` | 256 / 8,388,608 | Per-origin connection cap and maximum upload size |
| `Rate__Algorithm` | `Gcra` | Also `TokenBucket` or `SlidingWindow` |
| `Rate__Limit` / `Rate__Period` / `Rate__Burst` | 10 / 1 s / 0 | 1–65,535 requests per 1 ms–1 day. Zero burst means use the rate limit. |
| `Rate__ShardCount` / `Rate__MaxKeysPerShard` | 64 / 1,024 | Power of two up to 4,096 shards. At most 4,194,304 slots in total. |
| `Rate__IdleTimeout` | 2 min | Time since the last attempt, including rejections |
| `Circuit__WindowSize` / `Circuit__MinimumCalls` | 20 / 10 | Outcome ring size and minimum completed sample |
| `Circuit__ErrorPercent` / `Circuit__SlowPercent` | 50 / 50 | Independent trip thresholds, each 1–100 |
| `Circuit__SlowThreshold` | 1 s | Slow first-byte boundary |
| `Circuit__OpenDuration` / `Circuit__ProbeCount` | 5 s / 1 | Cooldown and recovery group size, from 1 to 20 probes |

### Wire behavior

- For each admission decision the proxy sets `X-RateLimit-Limit`, `X-RateLimit-Remaining` and `X-RateLimit-Reset` on the response. Limit means immediate capacity. Reset is the number of seconds until full recovery if idle, rounded up.
- Rate admission runs first. A 429 includes `Retry-After` in whole seconds rounded up. For upstream 429s, the proxy preserves numeric delays, converts HTTP dates to seconds relative to the upstream date when available, and defaults to one second for a missing or invalid delay. With capacity available, an open circuit or exhausted probe budget returns 503 and `X-Circuit-State: Open`. A circuit rejection consumes rate capacity.
- A trusted peer's `X-Forwarded-For` list is traversed from right to left until the first untrusted address. A malformed trusted suffix falls back to the socket peer. The sidecar replaces forwarding headers and removes connection-specific fields. Keep [ASP.NET Core automatic forwarding](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer?view=aspnetcore-10.0) disabled so only one layer interprets the chain.
- The proxy never follows redirects or shares a cookie jar. `ResponseHeadersRead` and a pooled buffer allow streaming uploads and responses. Time to first byte (TTFB) ends at the first response body read, or EOF for a bodyless reply, and excludes time spent waiting on the downstream client to upload a request body. Headers alone cannot disguise a slow first token, and a stalled client upload returns 408 and abandons its permit without tripping the circuit breaker.
- Upstream 5xx and transport failures before the first byte count against the breaker. Transport failures produce 502 and upstream deadlines produce 504. A client cancellation or stalled request upload releases the permit. Later stream errors abort the partial response and increment `streamErrors` without recording a second outcome. Requests are never replayed. A timing fault is logged and the missing latency sample is skipped. The proxy still records the upstream status and releases the permit if recording fails.
- `GET` and `HEAD /healthz` indicate local liveness. `GET` and `HEAD /metrics` return JSON (or headers on `HEAD`) with admissions, drops, circuit rejections, failures, policy errors, stream errors, breaker state, active keys and nearest-rank p50/p95/p99 TTFB in milliseconds over the last 512 samples. Unsupported methods on `/healthz` and `/metrics` return 405 locally without forwarding upstream. These operational endpoints bypass admission.

## Sandbox limits

The sandbox uses the production `Limiter.Proxy.Sidecar` handler in the demo process. `POST /api/probe` makes an actual HTTP round trip to a second Kestrel listener bound to loopback. Visitors cannot provide an upstream address or change the independent production proxy. A simulation drives the same session's policy in memory, with delayed synthetic outcomes and no external network load.

- Up to five simultaneous anonymous sessions. Each has one SSE stream, an HttpOnly same-site cookie and a 90-second idle expiry. SSE updates do not keep an abandoned tab alive.
- Each session has a rolling budget of 100 simulated requests/s, 20 HTTP probes/s with at most ten in flight, and 12 control calls/s. Restarting a run cannot reset these safety budgets. Runs stop after 30 seconds. Safety rejections are separate from policy decisions.
- Steady sends 8/s from one simulated key. Burst sends 32 at once each second from four keys. Spike requests 100/s for one second, then 8/s for four seconds. The scheduler drops missed work after a pause.
- The chaos options are healthy, alternating 500s and a 1.5-second first-byte delay. The chart derives rolling counts from `/api/events` every 200 ms. Heap is the demo process's managed memory, shared by all sessions. The browser retains up to 100 real probe responses in memory.

The dashboard is plain HTML, CSS and JavaScript with local [Geist](src/Limiter.Demo/wwwroot/fonts/geist-LICENSE.txt) and [Geist Mono](src/Limiter.Demo/wwwroot/fonts/geist-mono-LICENSE.txt) fonts.
