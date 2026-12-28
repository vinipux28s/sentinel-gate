# Performance audit

Run `bash benchmarks/audit.sh` from the repository root on Linux with `RUNNER_TEMP` (optional, defaults to `/tmp`) and `GITHUB_STEP_SUMMARY` (optional). By default `BASELINE_REF` compares `v0.2.1` against `HEAD` across two interleaved `A-B-A-B` launches (`baseline1 → candidate1 → baseline2 → candidate2`), followed by `.NET` ecosystem library comparisons (`EcosystemRate`, `EcosystemBreaker`, `BreakerContention`, `PartitionedContention`), single-limiter mixed workloads (`FocusedTraffic`, `Zipf`, `KeyChurn` at 65,536 slots with active expiry scans, BenchmarkDotNet-backed `ReturningClients`), high-cardinality unique-IP churn (`--ecosystem-churn`), RyuJIT disassembly (`--disasm`), and pinned HTTP benchmarks (`benchmarks/http/run.sh`). `FILTER` accepts a BenchmarkDotNet glob for targeted paired runs. Reports write under `artifacts/audit`.

## Suites

- **Paired `v0.2.1 → HEAD` (`HotPath`, `MidBurst`, `BreakerPath`, `Contention`):** Compiles identical benchmark sources against the baseline worktree and `HEAD`. `Contention` runs 1,048,576-operation batches across 1, 2, 4, and 8 workers to keep barrier overhead low on 4-vCPU runners. The summary script fails if any `Limiter.Core` case allocates managed memory.
- **Ecosystem comparison (`EcosystemRate`, `EcosystemBreaker`, `BreakerContention`, `PartitionedContention`, `EcosystemChurn`):** Compares `Limiter.Core` against `System.Threading.RateLimiting` (`10.0.16`), `Polly.Core` / `Polly.RateLimiting` (`8.9.1`), and `AspNetCoreRateLimit` (`5.0.0`) with per-target `[GlobalSetup]` / `[GlobalCleanup]` isolation so background replenishment timers never run during unrelated measurements.
- **HTTP server & reverse proxy (`benchmarks/http/run.sh`):** Checks `oha` `v1.17.0` with SHA-256 and splits CPUs evenly when `nproc >= 4` (2 vCPUs for `oha`, 2 vCPUs for Kestrel and proxy on 4-vCPU runners; 1 vs rest on 2–3 vCPUs). Each mode records fixed 1,000 req/s latency-corrected (`--latency-correction`) percentiles and unpaced saturation throughput across direct Kestrel, in-process `Limiter.Core`, in-process `Microsoft.AspNetCore.RateLimiting`, `Limiter.Proxy` (baseline, `HEAD`, multi-chunk `/stream`, and 8-IP forwarded multi-client traffic), and `Yarp.ReverseProxy` (`2.3.0`).

## Local x64 / ARM64 instruction audit

```sh
dotnet run -c Release --project benchmarks/Limiter.Benchmarks -- \
  --filter '*.BreakerPath.*' '*.HotPath.Gcra*' \
  --disasm --disasmDepth 4 --iterationCount 3 --warmupCount 2 --invocationCount 2097152
```
