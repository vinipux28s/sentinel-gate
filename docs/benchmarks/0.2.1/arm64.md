## Paired performance audit (v0.2.0 → v0.2.1 / HEAD)

Values are mean ns/op across two interleaved A-B-A-B runs. ± shows the larger individual BenchmarkDotNet 99.9% CI half-width. Negative deltas are faster.

| Case | v0.2.0 (R1 / R2) | v0.2.1 HEAD (R1 / R2) | Mean v0.2.0 → HEAD | Δ | B/op |
|---|---:|---:|---:|---:|---:|
| BreakerPath.AdmitAndRecord | 15.28 / 16.01 | 16.53 / 15.40 | 15.64 ± 0.07 → 15.96 ± 0.10 | +2.0% | 0 B → 0 B |
| BreakerPath.AdmitTimestampAndRecord | 78.32 / 78.45 | 78.85 / 78.18 | 78.38 ± 0.51 → 78.52 ± 0.11 | +0.2% | 0 B → 0 B |
| BreakerPath.RejectOpen | 37.34 / 36.48 | 35.09 / 35.21 | 36.91 ± 0.08 → 35.15 ± 0.24 | -4.8% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=1 Uniform=False | 73.90 / 74.01 | 73.25 / 73.04 | 73.96 ± 0.32 → 73.15 ± 0.55 | -1.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=1 Uniform=True | 82.49 / 82.61 | 82.14 / 81.66 | 82.55 ± 1.03 → 81.90 ± 1.43 | -0.8% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=2 Uniform=False | 178.01 / 184.57 | 159.26 / 140.88 | 181.29 ± 88.47 → 150.07 ± 59.03 | -17.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=2 Uniform=True | 72.71 / 73.32 | 73.69 / 73.55 | 73.01 ± 1.49 → 73.62 ± 2.84 | +0.8% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=4 Uniform=False | 218.98 / 262.34 | 245.20 / 210.93 | 240.66 ± 17.54 → 228.06 ± 24.66 | -5.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=4 Uniform=True | 40.59 / 40.64 | 41.50 / 41.43 | 40.62 ± 2.01 → 41.47 ± 9.03 | +2.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=8 Uniform=False | 313.04 / 246.69 | 260.80 / 223.14 | 279.87 ± 29.51 → 241.97 ± 24.40 | -13.5% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=8 Uniform=True | 45.39 / 46.67 | 47.28 / 43.73 | 46.03 ± 9.41 → 45.50 ± 15.69 | -1.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=16 Uniform=False | 363.20 / 266.87 | 263.10 / 277.92 | 315.03 ± 31.30 → 270.51 ± 32.74 | -14.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=16 Uniform=True | 50.23 / 52.47 | 46.52 / 45.42 | 51.35 ± 15.90 → 45.97 ± 19.94 | -10.5% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=1 Uniform=False | 75.91 / 75.99 | 76.10 / 75.93 | 75.95 ± 1.36 → 76.02 ± 0.38 | +0.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=1 Uniform=True | 85.14 / 84.51 | 84.86 / 84.91 | 84.83 ± 1.70 → 84.88 ± 0.69 | +0.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=2 Uniform=False | 198.16 / 189.02 | 194.19 / 151.43 | 193.59 ± 47.84 → 172.81 ± 48.66 | -10.7% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=2 Uniform=True | 73.89 / 75.59 | 73.39 / 73.62 | 74.74 ± 6.84 → 73.50 ± 1.93 | -1.7% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=4 Uniform=False | 261.88 / 287.39 | 239.46 / 268.71 | 274.63 ± 31.71 → 254.08 ± 9.11 | -7.5% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=4 Uniform=True | 44.21 / 45.16 | 49.40 / 41.22 | 44.69 ± 14.29 → 45.31 ± 30.48 | +1.4% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=8 Uniform=False | 263.34 / 250.06 | 270.18 / 280.27 | 256.70 ± 35.58 → 275.23 ± 10.54 | +7.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=8 Uniform=True | 45.29 / 43.70 | 47.78 / 47.90 | 44.50 ± 15.15 → 47.84 ± 6.91 | +7.5% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=16 Uniform=False | 358.56 / 259.33 | 201.64 / 292.33 | 308.94 ± 60.81 → 246.98 ± 15.21 | -20.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=16 Uniform=True | 53.57 / 52.24 | 49.13 / 47.94 | 52.91 ± 14.58 → 48.53 ± 25.29 | -8.3% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=1 Uniform=False | 75.46 / 75.42 | 75.37 / 75.29 | 75.44 ± 0.75 → 75.33 ± 1.48 | -0.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=1 Uniform=True | 84.77 / 84.56 | 85.79 / 83.90 | 84.66 ± 3.24 → 84.84 ± 1.04 | +0.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=2 Uniform=False | 203.05 / 169.80 | 167.78 / 183.16 | 186.43 ± 70.97 → 175.47 ± 122.55 | -5.9% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=2 Uniform=True | 73.25 / 73.25 | 73.62 / 73.58 | 73.25 ± 0.65 → 73.60 ± 2.07 | +0.5% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=4 Uniform=False | 261.67 / 206.27 | 220.83 / 250.72 | 233.97 ± 20.36 → 235.78 ± 9.52 | +0.8% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=4 Uniform=True | 41.39 / 41.59 | 41.73 / 40.98 | 41.49 ± 9.93 → 41.35 ± 4.39 | -0.3% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=8 Uniform=False | 249.72 / 225.01 | 260.71 / 239.12 | 237.37 ± 16.85 → 249.91 ± 15.98 | +5.3% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=8 Uniform=True | 49.27 / 42.58 | 48.81 / 47.11 | 45.92 ± 8.33 → 47.96 ± 12.29 | +4.4% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=16 Uniform=False | 276.03 / 242.46 | 258.18 / 270.08 | 259.25 ± 30.11 → 264.13 ± 11.32 | +1.9% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=16 Uniform=True | 51.54 / 47.95 | 52.01 / 52.61 | 49.75 ± 10.23 → 52.31 ± 20.15 | +5.2% | 0 B → 0 B |
| HotPath.Gcra Denied=False | 59.68 / 59.25 | 61.15 / 60.87 | 59.47 ± 0.25 → 61.01 ± 0.17 | +2.6% | 0 B → 0 B |
| HotPath.TokenBucket Denied=False | 62.03 / 62.33 | 63.55 / 63.19 | 62.18 ± 0.18 → 63.37 ± 0.23 | +1.9% | 0 B → 0 B |
| HotPath.SlidingWindow Denied=False | 61.05 / 60.47 | 64.25 / 62.33 | 60.76 ± 0.39 → 63.29 ± 0.42 | +4.2% | 0 B → 0 B |
| HotPath.FrameworkTokenBucket Denied=False | 39.24 / 28.76 | 40.79 / 28.76 | 34.00 ± 54.03 → 34.77 ± 56.39 | +2.3% | 0 B → 0 B |
| HotPath.LockedDictionary Denied=False | 63.91 / 62.10 | 63.20 / 62.00 | 63.00 ± 0.16 → 62.60 ± 0.07 | -0.6% | 0 B → 0 B |
| HotPath.Gcra Denied=True | 55.91 / 56.44 | 57.75 / 56.45 | 56.17 ± 0.16 → 57.10 ± 0.17 | +1.6% | 0 B → 0 B |
| HotPath.TokenBucket Denied=True | 57.72 / 60.13 | 58.92 / 58.39 | 58.92 ± 0.35 → 58.66 ± 0.10 | -0.5% | 0 B → 0 B |
| HotPath.SlidingWindow Denied=True | 57.05 / 55.89 | 57.83 / 56.92 | 56.47 ± 0.12 → 57.38 ± 0.28 | +1.6% | 0 B → 0 B |
| HotPath.FrameworkTokenBucket Denied=True | 30.75 / 30.81 | 31.26 / 30.44 | 30.78 ± 0.33 → 30.85 ± 0.76 | +0.2% | 40 B → 40 B |
| HotPath.LockedDictionary Denied=True | 50.42 / 51.08 | 51.23 / 50.38 | 50.75 ± 0.35 → 50.80 ± 0.25 | +0.1% | 0 B → 0 B |
| MidBurst.GcraPartialDebt | 29.59 / 26.26 | 26.24 / 27.23 | 27.93 ± 0.11 → 26.73 ± 0.08 | -4.3% | 0 B → 0 B |
| MidBurst.TokenBucketFractionalCarry | 29.47 / 29.84 | 27.91 / 32.00 | 29.66 ± 0.31 → 29.95 ± 0.03 | +1.0% | 0 B → 0 B |

### Ecosystem comparison (.NET 10 libraries vs Limiter.Core v0.2.1)

| Case | Mean ns/op ± error | Allocated |
|---|---:|---:|
| BreakerContention.LimiterClosed Threads=1 | 95.22 ± 0.40 | 0 B |
| BreakerContention.LimiterOpen Threads=1 | 63.41 ± 0.16 | 0 B |
| BreakerContention.PollyClosed Threads=1 | 372.22 ± 620.40 | 0 B |
| BreakerContention.PollyOpen Threads=1 | 412.80 ± 511.13 | 200 B |
| BreakerContention.LimiterClosed Threads=4 | 120.91 ± 19.51 | 0 B |
| BreakerContention.LimiterOpen Threads=4 | 25.60 ± 15.09 | 0 B |
| BreakerContention.PollyClosed Threads=4 | 386.74 ± 2.65 | 0 B |
| BreakerContention.PollyOpen Threads=4 | 435.95 ± 139.27 | 200 B |
| BreakerContention.LimiterClosed Threads=16 | 93.69 ± 2.79 | 0 B |
| BreakerContention.LimiterOpen Threads=16 | 25.10 ± 5.13 | 0 B |
| BreakerContention.PollyClosed Threads=16 | 418.81 ± 44.75 | 0 B |
| BreakerContention.PollyOpen Threads=16 | 403.82 ± 135.81 | 200 B |
| EcosystemBreaker.LimiterCoreAdmitAndRecord | 14.43 ± 0.01 | 0 B |
| EcosystemBreaker.LimiterCoreAdmitTimestampAndRecord | 78.79 ± 0.06 | 0 B |
| EcosystemBreaker.LimiterCoreRejectOpen | 35.68 ± 0.06 | 0 B |
| EcosystemBreaker.PollyV8AdmitAndRecord | 168.11 ± 0.17 | 0 B |
| EcosystemBreaker.PollyV8RejectOpen | 243.49 ± 0.59 | 200 B |
| EcosystemRate.LimiterCoreGcra Denied=False | 59.82 ± 0.12 | 0 B |
| EcosystemRate.LimiterCoreTokenBucket Denied=False | 62.86 ± 0.06 | 0 B |
| EcosystemRate.LimiterCoreSlidingWindow Denied=False | 62.79 ± 0.08 | 0 B |
| EcosystemRate.DotNetPartitionedTokenBucket Denied=False | 82.68 ± 0.23 | 128 B |
| EcosystemRate.DotNetPartitionedSlidingWindow Denied=False | 94.39 ± 0.93 | 192 B |
| EcosystemRate.DotNetSingleTokenBucket Denied=False | 28.81 ± 0.05 | 0 B |
| EcosystemRate.PollyV8RateLimiter Denied=False | 445.18 ± 184.74 | 160 B |
| EcosystemRate.AspNetCoreRateLimit Denied=False | 1527.69 ± 1.64 | 1016 B |
| EcosystemRate.LockedDictionary Denied=False | 60.87 ± 0.04 | 0 B |
| EcosystemRate.LimiterCoreGcra Denied=True | 56.36 ± 0.06 | 0 B |
| EcosystemRate.LimiterCoreTokenBucket Denied=True | 57.86 ± 0.06 | 0 B |
| EcosystemRate.LimiterCoreSlidingWindow Denied=True | 57.58 ± 0.37 | 0 B |
| EcosystemRate.DotNetPartitionedTokenBucket Denied=True | 90.28 ± 1.55 | 168 B |
| EcosystemRate.DotNetPartitionedSlidingWindow Denied=True | 93.99 ± 0.53 | 192 B |
| EcosystemRate.DotNetSingleTokenBucket Denied=True | 31.15 ± 0.19 | 40 B |
| EcosystemRate.PollyV8RateLimiter Denied=True | 83990.60 ± 7681.25 | 38005 B |
| EcosystemRate.AspNetCoreRateLimit Denied=True | 1537.77 ± 3.04 | 1024 B |
| EcosystemRate.LockedDictionary Denied=True | 51.17 ± 0.26 | 0 B |
| PartitionedContention.LimiterCoreGcra Threads=1 Uniform=False | 73.64 ± 0.39 | 0 B |
| PartitionedContention.LimiterCoreTokenBucket Threads=1 Uniform=False | 75.75 ± 0.13 | 0 B |
| PartitionedContention.DotNetPartitionedTokenBucket Threads=1 Uniform=False | 89.24 ± 3.02 | 128 B |
| PartitionedContention.LimiterCoreGcra Threads=1 Uniform=True | 82.11 ± 1.87 | 0 B |
| PartitionedContention.LimiterCoreTokenBucket Threads=1 Uniform=True | 84.46 ± 0.36 | 0 B |
| PartitionedContention.DotNetPartitionedTokenBucket Threads=1 Uniform=True | 99.61 ± 3.72 | 128 B |
| PartitionedContention.LimiterCoreGcra Threads=4 Uniform=False | 207.28 ± 12.95 | 0 B |
| PartitionedContention.LimiterCoreTokenBucket Threads=4 Uniform=False | 283.76 ± 19.89 | 0 B |
| PartitionedContention.DotNetPartitionedTokenBucket Threads=4 Uniform=False | 337.69 ± 16.09 | 128 B |
| PartitionedContention.LimiterCoreGcra Threads=4 Uniform=True | 45.02 ± 10.24 | 0 B |
| PartitionedContention.LimiterCoreTokenBucket Threads=4 Uniform=True | 41.43 ± 1.43 | 0 B |
| PartitionedContention.DotNetPartitionedTokenBucket Threads=4 Uniform=True | 137.47 ± 5.99 | 128 B |
| PartitionedContention.LimiterCoreGcra Threads=16 Uniform=False | 286.63 ± 15.94 | 0 B |
| PartitionedContention.LimiterCoreTokenBucket Threads=16 Uniform=False | 236.02 ± 11.62 | 0 B |
| PartitionedContention.DotNetPartitionedTokenBucket Threads=16 Uniform=False | 264.75 ± 8.78 | 128 B |
| PartitionedContention.LimiterCoreGcra Threads=16 Uniform=True | 50.83 ± 8.92 | 0 B |
| PartitionedContention.LimiterCoreTokenBucket Threads=16 Uniform=True | 54.21 ± 12.51 | 0 B |
| PartitionedContention.DotNetPartitionedTokenBucket Threads=16 Uniform=True | 139.16 ± 4.29 | 128 B |

### Candidate workloads

| Case | ns/op ± error | Allocated |
|---|---:|---:|
| DeniedHotKey.Reject Threads=1 | 67.86 ± 0.76 | 0 B |
| DeniedHotKey.Reject Threads=2 | 127.00 ± 0.32 | 0 B |
| DeniedHotKey.Reject Threads=4 | 127.26 ± 0.55 | 0 B |
| DeniedHotKey.Reject Threads=8 | 132.86 ± 5.03 | 0 B |
| DeniedHotKey.Reject Threads=16 | 138.84 ± 3.86 | 0 B |
| FocusedCapacity.MillionUniqueIps Keys=16384 | 194600000.00 ± 1040000.00 | 0 B |
| FocusedCapacity.MillionUniqueIps Keys=65536 | 240200000.00 ± 4310000.00 | 0 B |
| FocusedCapacity.MillionUniqueIps Keys=131072 | 271900000.00 ± 9160000.00 | 0 B |
| ReturningClients.Replay Capacity=16384 | 143.10 ± 107.11 | 0 B |
| ReturningClients.Replay Capacity=65536 | 142.70 ± 73.73 | 0 B |
| Zipf.Acquire DeniedPercent=0 | 84.96 ± 1.04 | 0 B |
| Zipf.Acquire DeniedPercent=50 | 92.21 ± 3.43 | 0 B |
| Zipf.Acquire DeniedPercent=100 | 80.28 ± 3.88 | 0 B |

Returning clients with frozen time and one permit per client

```csv
capacity,return_hit_fraction,active_evictions,quota_resets,median_rps,min_rps,max_rps
16384,0.431339,403023,149071,8325164,8272332,8385790
65536,0.948174,218386,13586,8026971,7914773,8081635
```

High-cardinality unique-IP churn & retained heap

```csv
library,unique_ips,median_rps,allocated_bytes_per_op,retained_heap_bytes
Limiter.Core (65536 cap),200000,2388813,0,4556920
System.Threading.RateLimiting Partitioned,200000,1082302,648,50012064
AspNetCoreRateLimit (MemoryCache),50000,328211,1091,10863912
```

### HTTP (Kestrel, Limiter.Proxy v0.2.0 & v0.2.1, and Microsoft YARP 2.3.0)

| Mode | RPS | P50 ms | P95 ms | P99 ms |
|---|---:|---:|---:|---:|
| admitted-fixed | 1000 | 0.352 | 0.593 | 1.051 |
| admitted-saturation | 28259 | 1.073 | 1.714 | 2.203 |
| admitted-v020-fixed | 1000 | 0.371 | 0.597 | 1.063 |
| admitted-v020-saturation | 26882 | 1.112 | 1.84 | 2.556 |
| denied-fixed | 1000 | 0.113 | 0.208 | 0.268 |
| denied-saturation | 111144 | 0.278 | 0.368 | 0.622 |
| denied-v020-fixed | 1000 | 0.114 | 0.21 | 0.287 |
| denied-v020-saturation | 108212 | 0.284 | 0.4 | 0.643 |
| direct-fixed | 1000 | 0.115 | 0.208 | 0.332 |
| direct-saturation | 108094 | 0.282 | 0.438 | 0.682 |
| inproc-aspnet-fixed | 1000 | 0.111 | 0.143 | 0.225 |
| inproc-aspnet-saturation | 113202 | 0.268 | 0.364 | 0.697 |
| inproc-fixed | 1000 | 0.106 | 0.133 | 0.166 |
| inproc-saturation | 109885 | 0.28 | 0.396 | 0.665 |
| yarp-admitted-fixed | 1000 | 0.392 | 0.646 | 1.409 |
| yarp-admitted-saturation | 24813 | 1.199 | 2.025 | 2.646 |
| yarp-denied-fixed | 1000 | 0.114 | 0.234 | 0.374 |
| yarp-denied-saturation | 117347 | 0.252 | 0.387 | 0.726 |
