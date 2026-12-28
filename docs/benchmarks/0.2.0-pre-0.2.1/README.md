# Pre-0.2.1 paired benchmark evidence (run 51628704501)

Historical pre-`0.2.1` run kept separate from `0.3.0` measurements. [Run 51628704501](https://github.com/vinipux28s/sentinel-gate/actions/runs/51628704501) compared baseline `d953a348ffdcbbc33ef112aca279bf4e5949aa21` with candidate `2370d46fa4115c35f21a840edbd4e4110e314dc7`. The unmodified summaries label the candidate HEAD.

- [x64 results](x64.md) on AMD EPYC 7763 64-Core Processor, 4 vCPUs.
- [ARM64 results](arm64.md) on Neoverse-V3, 4 vCPUs.

Both runners used Ubuntu 24.04.5, SDK 10.0.405 and .NET 10.0.16. Each ran baseline, candidate, baseline, candidate with the same benchmark harness. The error column measures variation within a launch. It excludes differences between launches. The returning-client and HTTP workloads ran on the candidate only.

## ARM64 admission

The following means in ns/op come from the HotPath and Contention CSVs in the ARM64 artifact.

| Case | Baseline 1 | Candidate 1 | Baseline 2 | Candidate 2 |
|---|---:|---:|---:|---:|
| GCRA admit | 59.24 | 65.22 | 58.91 | 59.09 |
| Token bucket admit | 73.91 | 62.80 | 62.81 | 62.79 |
| Token bucket deny | 62.93 | 56.06 | 71.66 | 56.09 |
| GCRA, 16 workers on one key | 322.41 | 245.47 | 305.23 | 275.03 |

The first pair accounts for most of the 3.08 ns GCRA increase and the improvement in token bucket admissions. The second pair differed by 0.18 ns and −0.02 ns respectively. Both GCRA contention pairs improved.

In both ARM64 HotPath assembly reports, Gcra and TokenBucket each stop after 312 bytes at `add x1, x1, x2` while computing the bucket address. The visible prologues reserve the same 0xd0-byte frame. Within each method the differences are hash constants and branch addresses. The export ends before the decision loop, leaving spills and alignment unresolved. Successful first attempts skip the retry. We retained the shared loop because both contended runs improved and the traces did not identify a safe change.

## Open circuit

The x64 candidate BreakerPath report shows the SystemTimeProvider check, indirect timestamp call, conversion to ticks and `imul rdi,2710` (10,000 decimal) before comparing the deadline. The ARM64 RejectOpen report shows a call to TryEnter but stops after its 48-byte prologue. The shared source reads the monotonic clock on the open path. TryEnter returns a permit decision and does not compute RetryAfter.

Rejecting an open circuit took 27.47 ns longer than admitting and recording a successful call on x64 and 18.55 ns longer on ARM64. The trace covers complete paths without identifying the native clock function or isolating its cost.
