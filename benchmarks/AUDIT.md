# Performance audit

Run `bash benchmarks/audit.sh` from the repository root on Linux with a fresh RUNNER_TEMP directory and GITHUB_STEP_SUMMARY set to an output file. Both checkouts run the candidate harness against their own core sources. FILTER accepts a BenchmarkDotNet glob for the paired cases. Use an empty filter for the full comparison. The script writes reports under artifacts/audit. When workers outnumber CPUs, results include scheduling overhead. Contention times are elapsed batch time divided by requests.

The returning-client trace alternates a first visit with a return from a rotating pool of 8,192 primed clients. With a frozen clock and one permit, every allowed return indicates lost quota history. Every insertion beyond resident growth evicts an active entry. Hit fraction uses only returning visits. The separate replay reports throughput over both types of visits.

Run `bash benchmarks/http/run.sh` for HTTP only. Linux CPUs must include 0 through nproc minus one. DURATION and QPS default to 8s and 1000. Saturation is the achieved rate at 32 connections with one generator CPU. Fixed-rate latencies include oha's scheduling correction. The script checks response codes and transport errors.

## Local x64 instruction audit

On .NET 10.0.15, run the following against each revision and retain the generated assembly reports in separate directories.

```sh
dotnet run -c Release --project benchmarks/Limiter.Benchmarks -- --filter '*BreakerPath*' '*HotPath.Gcra*' --disasm --disasmDepth 4 --iterationCount 3 --warmupCount 2 --invocationCount 4194304
```

Open rejection reads a monotonic timestamp and converts elapsed time to ticks. A successful closed record below threshold skips the clock. The previous conversion from ticks to milliseconds used a high multiply, shifts and sign correction. Comparing ticks against the stored millisecond deadline multiplied by 10,000 uses one immediate multiply. The 46-bit payload product fits in 60 bits. This preserves the rounded deadline for nonnegative monotonic elapsed time.

After a failed quota CAS the admitted GCRA path replaced a slot pointer load and state reload with a register move from RAX before sampling the clock again. Breaker recording also reuses RAX and still checks the generation. Probe admission keeps its generation-before-word read order. No change to the pin protocol, the 64-byte slot stride or the timestamp representation. Larger strides cannot separate writers to the same slot. Backoff lacks evidence of a benefit. The local run did not meet the open rejection latency target. Native ARM64 disassembly is required to assess the original observation.
