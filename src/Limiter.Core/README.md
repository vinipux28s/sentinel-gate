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
    Console.WriteLine($"Retry in {decision.RetryAfterMs} ms");
else if (breaker.TryEnter(out var permit))
    breaker.Complete(permit, failed: false, timeToFirstByte: TimeSpan.FromMilliseconds(20));
else
    Console.WriteLine("Circuit unavailable");
```

Complete each granted permit once with the actual outcome and first-byte latency.
For client cancellation, call `breaker.Abandon(permit)` instead.

[BenchmarkDotNet results](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#benchmarks)
on an Intel Core i5-1235U with .NET 10 measured mean admitted requests for a resident key
at 75.72 ns for GCRA, 49.02 ns for token bucket and 63.81 ns for sliding window.
All three allocated 0 B per decision. These measurements exclude HTTP and TLS.

[Source](https://gitlab.com/vinipux28/sentinel-gate) ·
[Start Docker Compose](https://gitlab.com/vinipux28/sentinel-gate/-/blob/main/README.md#quick-start) ·
[Live demo](https://sentinel-gate.oleksandr-vinichenko.com/)
