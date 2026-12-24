## Paired performance audit

Values are mean ns/op across two runs. ± shows the larger individual BenchmarkDotNet error, not a pooled confidence interval. Negative deltas are faster.

| Case | v0.2.0 | HEAD | Δ | B/op baseline → HEAD |
|---|---:|---:|---:|---:|
| BreakerPath.AdmitAndRecord | 17.17 ± 0.04 | 17.31 ± 0.04 | +0.8% | 0 B → 0 B |
| BreakerPath.RejectOpen | 38.03 ± 0.06 | 35.86 ± 0.12 | -5.7% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=1 Uniform=False | 77.28 ± 0.74 | 77.20 ± 0.28 | -0.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=1 Uniform=True | 86.55 ± 0.89 | 86.54 ± 2.45 | -0.0% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=2 Uniform=False | 174.32 ± 78.12 | 189.11 ± 18.43 | +8.5% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=2 Uniform=True | 78.23 ± 6.12 | 81.06 ± 6.62 | +3.6% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=4 Uniform=False | 291.76 ± 29.04 | 285.90 ± 13.13 | -2.0% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=4 Uniform=True | 47.31 ± 21.10 | 44.05 ± 5.87 | -6.9% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=8 Uniform=False | 299.90 ± 25.14 | 270.23 ± 19.32 | -9.9% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=8 Uniform=True | 51.00 ± 6.11 | 46.61 ± 13.25 | -8.6% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=16 Uniform=False | 313.82 ± 23.11 | 260.25 ± 12.82 | -17.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=Gcra Threads=16 Uniform=True | 50.22 ± 19.80 | 51.76 ± 12.15 | +3.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=1 Uniform=False | 81.42 ± 0.27 | 80.09 ± 0.30 | -1.6% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=1 Uniform=True | 89.48 ± 0.62 | 89.77 ± 1.60 | +0.3% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=2 Uniform=False | 180.70 ± 5.97 | 193.77 ± 14.33 | +7.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=2 Uniform=True | 79.92 ± 12.66 | 82.87 ± 2.23 | +3.7% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=4 Uniform=False | 316.63 ± 34.79 | 299.39 ± 20.34 | -5.4% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=4 Uniform=True | 46.55 ± 24.10 | 44.54 ± 8.59 | -4.3% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=8 Uniform=False | 292.56 ± 15.00 | 278.81 ± 30.32 | -4.7% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=8 Uniform=True | 48.94 ± 15.74 | 49.54 ± 30.52 | +1.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=16 Uniform=False | 312.55 ± 31.55 | 299.39 ± 31.48 | -4.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=TokenBucket Threads=16 Uniform=True | 53.58 ± 14.27 | 54.42 ± 15.46 | +1.6% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=1 Uniform=False | 79.04 ± 1.64 | 78.95 ± 1.16 | -0.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=1 Uniform=True | 88.18 ± 1.37 | 88.29 ± 1.80 | +0.1% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=2 Uniform=False | 197.12 ± 86.74 | 179.62 ± 60.32 | -8.9% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=2 Uniform=True | 81.94 ± 4.58 | 85.75 ± 6.59 | +4.6% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=4 Uniform=False | 319.93 ± 24.92 | 311.69 ± 26.41 | -2.6% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=4 Uniform=True | 45.29 ± 7.95 | 45.38 ± 13.73 | +0.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=8 Uniform=False | 307.44 ± 19.90 | 275.62 ± 26.20 | -10.4% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=8 Uniform=True | 48.16 ± 14.26 | 50.80 ± 12.19 | +5.5% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=16 Uniform=False | 295.84 ± 21.18 | 299.28 ± 12.83 | +1.2% | 0 B → 0 B |
| Contention.Acquire Algorithm=SlidingWindow Threads=16 Uniform=True | 53.59 ± 10.31 | 49.36 ± 21.57 | -7.9% | 0 B → 0 B |
| HotPath.Gcra Denied=False | 59.08 ± 0.05 | 62.16 ± 0.06 | +5.2% | 0 B → 0 B |
| HotPath.TokenBucket Denied=False | 68.36 ± 0.13 | 62.80 ± 0.24 | -8.1% | 0 B → 0 B |
| HotPath.SlidingWindow Denied=False | 61.89 ± 0.13 | 61.36 ± 0.09 | -0.9% | 0 B → 0 B |
| HotPath.FrameworkTokenBucket Denied=False | 29.86 ± 0.94 | 29.44 ± 0.49 | -1.4% | 0 B → 0 B |
| HotPath.LockedDictionary Denied=False | 48.06 ± 0.11 | 49.73 ± 1.25 | +3.5% | 0 B → 0 B |
| HotPath.Gcra Denied=True | 56.55 ± 0.11 | 53.32 ± 0.11 | -5.7% | 0 B → 0 B |
| HotPath.TokenBucket Denied=True | 67.30 ± 0.45 | 56.08 ± 0.16 | -16.7% | 0 B → 0 B |
| HotPath.SlidingWindow Denied=True | 56.16 ± 0.09 | 54.84 ± 0.14 | -2.4% | 0 B → 0 B |
| HotPath.FrameworkTokenBucket Denied=True | 32.26 ± 0.56 | 33.16 ± 0.64 | +2.8% | 40 B → 40 B |
| HotPath.LockedDictionary Denied=True | 45.46 ± 0.11 | 45.74 ± 0.05 | +0.6% | 0 B → 0 B |

### Candidate workloads

| Case | ns/op ± error | Allocated |
|---|---:|---:|
| DeniedHotKey.Reject Threads=1 | 69.49 ± 0.35 | 0 B |
| DeniedHotKey.Reject Threads=2 | 165.06 ± 4.18 | 0 B |
| DeniedHotKey.Reject Threads=4 | 162.42 ± 3.07 | 0 B |
| DeniedHotKey.Reject Threads=8 | 165.15 ± 3.09 | 0 B |
| DeniedHotKey.Reject Threads=16 | 162.96 ± 6.84 | 0 B |
| FocusedCapacity.MillionUniqueIps Keys=16384 | 176800000.00 ± 410000.00 | 0 B |
| FocusedCapacity.MillionUniqueIps Keys=65536 | 261000000.00 ± 35490000.00 | 0 B |
| FocusedCapacity.MillionUniqueIps Keys=131072 | 417000000.00 ± 23850000.00 | 0 B |
| ReturningClients.Replay Capacity=16384 | 123.30 ± 103.46 | 0 B |
| ReturningClients.Replay Capacity=65536 | 122.50 ± 65.84 | 0 B |
| Zipf.Acquire DeniedPercent=0 | 88.60 ± 0.18 | 0 B |
| Zipf.Acquire DeniedPercent=50 | 85.33 ± 0.63 | 0 B |
| Zipf.Acquire DeniedPercent=100 | 79.46 ± 0.29 | 0 B |

Returning clients with frozen time and one permit per client

```csv
capacity,return_hit_fraction,active_evictions,quota_resets,requests_per_second
16384,0.447182,398870,144918,6203065
65536,0.945370,219121,14321,7317624
```

### HTTP

| Mode | RPS | P50 ms | P95 ms | P99 ms |
|---|---:|---:|---:|---:|
| admitted-fixed | 1000 | 0.117 | 0.213 | 0.342 |
| admitted-saturation | 64142 | 0.465 | 0.848 | 1.24 |
| denied-fixed | 1000 | 0.051 | 0.073 | 0.097 |
| denied-saturation | 153914 | 0.215 | 0.255 | 0.347 |
| direct-fixed | 1000 | 0.051 | 0.073 | 0.119 |
| direct-saturation | 150576 | 0.186 | 0.264 | 0.358 |
| inproc-fixed | 1000 | 0.049 | 0.057 | 0.072 |
| inproc-saturation | 147000 | 0.19 | 0.268 | 0.409 |
