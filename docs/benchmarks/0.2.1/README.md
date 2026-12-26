# Limiter.Core 0.2.1 & .NET Ecosystem Benchmark Evidence

[GitHub Actions run 51925171761](https://github.com/vinipux28s/sentinel-gate/actions/runs/51925171761) executed on 26 December 2026 (`09:00 UTC`) across two native 4-vCPU Ubuntu 24.04 hosts running .NET SDK `10.0.405`, .NET Runtime `10.0.16`, BenchmarkDotNet `0.15.8`, and `oha` `v1.17.0`:

- **[x64 report](x64.md):** `Intel(R) Xeon(R) 6975P-C` (`x86-64-v4`, 2 cores × 2 threads/core = 4 vCPUs, 4 MiB L2 × 2, 480 MiB L3).
- **[ARM64 report](arm64.md):** `ARM Neoverse-N2` (`armv8.0-a`, 4 cores × 1 thread/core = 4 vCPUs, 4 MiB L2 × 4, 128 MiB L3).

Both jobs ran paired `A-B-A-B` process launches (`baseline1 → candidate1 → baseline2 → candidate2`) on the same VM, comparing baseline tag `v0.2.0` (`d953a348ffdcbbc33ef112aca279bf4e5949aa21`) against `v0.2.1` (`171cd4e57e70c3d821608f6f282075d6901ed9ac`, whose `src/` and `tests/` trees are identical to release tag `v0.2.1` at `07d1318edf50c23cc64e534281284997a6f9f371`). Immediately afterward on the same VMs, each job executed head-to-head comparisons against:

- `System.Threading.RateLimiting` `10.0.16` (`PartitionedRateLimiter<ClientKey>` with `TokenBucketRateLimiter` and `SlidingWindowRateLimiter`, plus unkeyed `TokenBucketRateLimiter`)
- `Polly.Core` `8.9.1` and `Polly.RateLimiting` `8.9.1` (`ResiliencePipeline<bool>` using `ResilienceContextPool.Shared` and zero-throw `ExecuteOutcomeAsync`)
- `AspNetCoreRateLimit` `5.0.0` (`IpRateLimitProcessor` with `MemoryCacheRateLimitCounterStore` and `AsyncKeyLockProcessingStrategy`)
- `Microsoft.AspNetCore.RateLimiting` (.NET 10 built-in `UseRateLimiter` middleware)
- `Yarp.ReverseProxy` `2.3.0` (Microsoft YARP reverse proxy paired with `UseRateLimiter` per-IP token buckets, `MaxConnectionsPerServer = 256`)

## Methodology & Skepticism Notes

1. **Isolated setups (`[GlobalSetup(Target = ...)]`):** Competitor limiters with background `AutoReplenishment` timers or `MemoryCache` instances initialize only for their own `[Benchmark]` methods and dispose in `[GlobalCleanup]`, preventing background timer callbacks from perturbing `Limiter.Core` timings.
2. **Non-saturated fractional paths (`MidBurst`):** Alongside `HotPath` (`65,535 permits/ms`), `MidBurst` steps a deterministic `3 req/s` (`Burst = 8`) schedule by `[3,333,333, 3,333,333, 3,333,334]` ticks (`10,000,000` ticks per 3 calls, zero cumulative drift) so every call exercises active GCRA debt (`0 < debt < tolerance`) and non-zero fractional remainder carry in the 48-bit token bucket.
3. **Symmetric circuit-breaker clock work:** `AdmitAndRecord` passes a constant `TimeSpan` (`10.56 ns` x64 / `14.43 ns` ARM64), whereas `AdmitTimestampAndRecord` includes two live `TimeProvider.System` reads (`60.43 ns` x64 / `78.79 ns` ARM64) to match the TTFB measurement work callers perform in production.
4. **Confidence intervals & round-to-round drift:** `±` columns in `x64.md` and `arm64.md` report the larger within-launch 99.9% confidence-interval half-width across the two launches; `R1 / R2` columns expose between-launch drift directly. On `v0.2.0 → v0.2.1`:
   - `BreakerPath.RejectOpen` improved in all four launches (`32.02 → 30.45 ns`, `−4.9%` on x64; `36.91 → 35.15 ns`, `−4.8%` on ARM64).
   - Single-thread `Gcra` and `TokenBucket` decisions stayed within ~1.5 ns of `v0.2.0` (`−0.9%` / `−0.2%` on x64; `+2.6%` / `+1.9%` on ARM64 after adding `ArgumentNullException` guards, non-negative monotonic clamping, and contended expiry rechecks).
   - Under 16-thread single-key contention (`Uniform = False`, 4.25× oversubscribed on 4 vCPUs), ARM64 (4 physical cores) improved by `14.1%–20.1%` for GCRA and TokenBucket, whereas x64 (2 physical cores × 2 SMT threads) traded `+10.3%–10.8%` on single-key retry loops for the contended `LastSeen` expiration recheck (`#4`). Multi-key uniform contention (`Uniform = True`, 4,096 keys) remained statistically indistinguishable (`35.0–39.9 ns` x64, `40.6–52.3 ns` ARM64).
5. **HTTP generator ceiling on non-forwarding paths:** `benchmarks/http/run.sh` pins `oha` (`-c 32`) to CPU `0` and the server/proxy processes to CPUs `1–3`. Forwarding modes (`admitted`, `admitted-v020`, `yarp-admitted`) run two full HTTP stacks on CPUs `1–3` (`24.8k–58.4k req/s`), well below CPU `0` saturation. Non-forwarding modes (`direct`, `inproc`, `inproc-aspnet`, `denied`, `yarp-denied`) converge near `108k–123k req/s` where single-core `oha` on CPU `0` becomes the primary bottleneck; compare those modes using the fixed 1,000 req/s latency-corrected percentiles (`P50`, `P95`, `P99`).
