# Independent review findings

The first review of `428e456` failed on three reproducible issues. The cases in [RecoveryTests.cs](../tests/Limiter.Tests/RecoveryTests.cs) exercise the original failures and their boundary conditions.

| Severity | Finding on the reviewed revision | Resolution |
| --- | --- | --- |
| High | An exception reading the timestamp before forwarding returned 500 and stranded the only recovery probe. A clock fault while recording a failed probe also left the circuit in HalfOpen. Subsequent requests still received 503 after 10,000 simulated seconds. | `27bf662` handles timing faults before and after the first read, keeps the actual transport result, and abandons the permit if completion throws. A later successful probe closes the circuit. |
| Medium | An upstream 429 with no `Retry-After` reached the client without the required header. | `ec7e6dd` supplies one second for absent or invalid delays, keeps numeric delays including zero, and converts HTTP dates to seconds. The status and body pass through. |
| Medium | After 65,536 open-and-recover cycles, completing a stale failed permit opened a healthy circuit because the 16-bit tag had wrapped. | `a1f9d8f` also validates the full generation of the permit. Tests cover both stale closed-state outcomes and stale recovery probes. |

The original reproduction now admits a replacement probe after the clock fault, preserves the closed state after rollover, returns `Retry-After: 1` for the upstream 429 and forwards the request on the first attempt when the timing clock fails.

Run the regression cases from the repository root with

```sh
dotnet test -c Release --filter FullyQualifiedName~RecoveryTests
```
