# Version Roadmap

This roadmap maps the findings from the post-`v0.2.0` systems audit into SemVer releases leading to `v1.0.0`.

| Release | Compatibility | Focus |
| --- | --- | --- |
| [`v0.2.1`](#v021--security-concurrency--wire-hardening-patch) | 100% backward-compatible with `v0.2.0` | Pre-`v0.3.0` critical/high DoS, concurrency, memory-safety, wire-protocol, and zero-boxing hot-path fixes |
| [`v0.3.0`](#v030--additive-resilience-ipv6-prefix-controls--benchmark-overhaul) | Additive public APIs only | `HalfOpen` probe lease timeouts, `/64` IPv6 prefix masking, early `RateLimitOptions` validation, `/metrics` scan coalescing, and benchmark overhaul |
| [`v0.4.0`](#v040--permit-ownership--adversarial-key-store-hardening) | Pre-1.0 breaking refinements | `IDisposable` ABA-proof `CircuitPermit` leases, seeded 64-bit keyed hashing, `O(1)` bounded-probe eviction, and `/64` IPv6 proxy default |
| [`v1.0.0`](#v100--high-core-scalability--public-api-freeze) | Stable 1.0 ABI/API freeze | Striped `CircuitBreaker` closed-state recording for high-core servers, explicit burst/pacing APIs, and 1.0 stability guarantees |

---

## `v0.2.1` — Security, Concurrency & Wire Hardening Patch

All changes in `v0.2.1` ship **before `v0.3.0`** with zero breaking public API changes to `Limiter.Core` and zero runtime package dependencies:

- **[#1](https://gitlab.com/vinipux28/sentinel-gate/-/issues/1) (Critical — Proxy Security/DoS):** Exclude downstream client request-body upload wait (`context.Request.Body.ReadAsync`) from upstream TTFB measurement so slow/stalled `POST` uploads (`Slowloris`) abandon their permit and return `408 Request Timeout` instead of tripping or holding open the shared `CircuitBreaker`.
- **[#2](https://gitlab.com/vinipux28/sentinel-gate/-/issues/2) (High — Proxy Concurrency):** Eliminate the `CancellationTokenSource` reuse/poisoning race between `FirstByteTimeout` and streaming `StreamIdleTimeout` reads, skip timer registration on synchronous socket reads, and honor the injected `TimeProvider` across timeouts and HTTP-date `Retry-After` normalization.
- **[#3](https://gitlab.com/vinipux28/sentinel-gate/-/issues/3) (High — Core Memory/Bitfield Safety):** Clamp `MonotonicClock` elapsed ticks to `>= 0` and cap `CircuitBreaker.Trip` `deadlineMs` to `PayloadMask` (`46` bits) so backward custom `TimeProvider` deltas or extreme synthetic clock jumps never bypass `OpenDuration` or corrupt `Mode`/`epoch` bits.
- **[#4](https://gitlab.com/vinipux28/sentinel-gate/-/issues/4) (Medium — Core Concurrency & Clock Wrap):** Re-verify `now - slot.LastSeen < _ttl` when `RateLimiter.Decide` retries a failed CAS with a newly sampled timestamp so paused threads cannot resurrect expired state or wrap the 48-bit `TokenBucket` refill clock.
- **[#5](https://gitlab.com/vinipux28/sentinel-gate/-/issues/5) (Medium — Proxy Concurrency):** Pre-fill `TrafficGate._latencies` with an uncommitted sentinel (`-1`) so concurrent `Snapshot()` calls during the first 512 completions never read unwritten `0`-tick entries into `P50`/`P95`/`P99`.
- **[#6](https://gitlab.com/vinipux28/sentinel-gate/-/issues/6) (Medium — Proxy Allocations):** Eliminate `StringValues` struct boxing in `ForwardingHeaders.ConnectionTokens` and `ClientIdentity.Scheme`, remove duplicate `header.Value.ToArray()` allocations on content headers, avoid redundant dual-stack `IPAddress.MapToIPv4()` allocations, reuse `HttpMethod.Parse` singletons, and cache `Sandbox` probe path delegates.
- **[#7](https://gitlab.com/vinipux28/sentinel-gate/-/issues/7) (Medium — Proxy Wire & Lifecycle):** Answer `HEAD /healthz` locally (and return `405` on unsupported methods for `/healthz` and `/metrics` instead of forwarding upstream), resolve `--healthcheck` port from `ASPNETCORE_URLS`, emit `X-Forwarded-Host`, parse rightmost `X-Forwarded-Proto` case-insensitively across comma-joined lists, omit synthetic `Content-Length: 0` on bodyless `GET`/`HEAD` with `Content-Type`, and stop mutating `HttpContext.Request.Path` in-place in `Sidecar.ForwardAsync`.
- **[#8](https://gitlab.com/vinipux28/sentinel-gate/-/issues/8) (Low — Core Public Contract):** Throw `ArgumentNullException` (instead of `NullReferenceException`) on `null` arguments in `ClientKey.FromAddress`, `RateLimiter`, and `CircuitBreaker`.
- **Core CAS & deadline micro-optimizations:** Reuse failed `Interlocked.CompareExchange` observations in `RateLimiter.Decide` and `CircuitBreaker.Record`, and compare elapsed ticks directly against the rounded breaker deadline without division.

---

## `v0.3.0` — Additive Resilience, IPv6 Prefix Controls & Benchmark Overhaul

- **[#9](https://gitlab.com/vinipux28/sentinel-gate/-/issues/9) (High — Core Lifecycle):** Add `CircuitOptions.ProbeTimeout` so leaked or hung `HalfOpen` permits automatically expire instead of permanently wedging recovery, and expose effective open-deadline expiry evaluation on `CircuitBreaker`.
- **[#10](https://gitlab.com/vinipux28/sentinel-gate/-/issues/10) (High — Core & Proxy IPv6):** Add `ClientKey.FromAddress(IPAddress, int ipv6PrefixLength)` and `ProxySettings.IPv6PrefixLength` to group client identities by `/64` (or custom prefix) and prevent single-subnet IPv6 rotation bypasses.
- **[#11](https://gitlab.com/vinipux28/sentinel-gate/-/issues/11) (Medium — Core Validation):** Move 48-bit `TokenBucket` `IdleTimeout` validation into `RateLimitOptions.Validate()`, document the bound in XML docs, and reject unsupported `Burst` overrides on `RateAlgorithm.SlidingWindow`.
- **[#12](https://gitlab.com/vinipux28/sentinel-gate/-/issues/12) (Medium — Proxy Telemetry):** Coalesce/cache `RateLimiter.ActiveKeys` table scans on `GET /metrics` and support internal-network ACLs for operational endpoints.
- **[#13](https://gitlab.com/vinipux28/sentinel-gate/-/issues/13) (High — Benchmarks):** Isolate `FrameworkTokenBucket`'s 1 ms `AutoReplenishment` timer from custom limiter runs, benchmark mid-burst partial-debt paths (`0 < debt <= tolerance`), add timestamped + multi-threaded `CircuitBreaker` contention benchmarks, replace 2-limiter `i % 2` denial traces and 1-shot `Stopwatch` runs, and eliminate single-IP / 1-CPU `oha` bottlenecks.

---

## `v0.4.0` — Permit Ownership & Adversarial Key-Store Hardening

- **[#14](https://gitlab.com/vinipux28/sentinel-gate/-/issues/14) (Medium — Breaking Core API):** Redesign `CircuitPermit` as an `IDisposable` auto-abandoning lease carrying issuing-breaker identity and monotonic single-use sequence tokens (eliminating `HalfOpen` ABA probe collisions, duplicate `Closed` completions, cross-breaker permit mixups, and silent `default` no-ops).
- **[#15](https://gitlab.com/vinipux28/sentinel-gate/-/issues/15) (High — Core Store & Proxy Default):** Replace 32-bit `HashCode.Combine` 16-bit bucket indexing and `O(MaxKeysPerShard)` `_writer`-locked `Interlocked.Exchange` sweeps with a per-limiter random-seeded 64-bit keyed hash and constant-bounded victim selection; default `ProxySettings.IPv6PrefixLength` to `64`.

---

## `v1.0.0` — High-Core Scalability & Public API Freeze

- **[#16](https://gitlab.com/vinipux28/sentinel-gate/-/issues/16) (Medium — Core Scalability & 1.0 Freeze):** Introduce striped closed-state outcome aggregation in `CircuitBreaker` to eliminate single-word `_word` CAS contention on 32–128 core hosts, finalize explicit burst vs. strict-pacing option semantics, and lock `Limiter.Core` 1.0 public API/ABI stability guarantees.
