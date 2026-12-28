import csv
import json
import os
import sys
from pathlib import Path
from statistics import mean

root = Path(sys.argv[1])


def nanoseconds(value):
    number, unit = value.split()
    return float(number.replace(",", "")) * {"ns": 1, "μs": 1000, "µs": 1000, "ms": 1e6, "s": 1e9}[unit]


def read(run):
    rows = {}
    for path in sorted((root / run / "results").glob("*-report.csv")):
        suite = path.name.split(".")[2].removesuffix("-report")
        with path.open(encoding="utf-8-sig") as file:
            for row in csv.DictReader(file):
                params = " ".join(f"{p}={row[p]}" for p in
                                  ("Algorithm", "Threads", "Uniform", "Denied", "DeniedPercent", "Capacity", "Keys")
                                  if p in row and row[p] != "")
                name = f"{suite}.{row['Method']} {params}".strip()
                if name in rows:
                    raise ValueError(f"duplicate {name}")
                rows[name] = nanoseconds(row["Mean"]), nanoseconds(row["Error"]), row["Allocated"]
    if not rows:
        raise ValueError(f"missing results for {run}")
    return rows


def is_limiter_core_case(name):
    if name.startswith(("HotPath.Framework", "HotPath.Locked")):
        return False
    if name.startswith("EcosystemRate."):
        return name.startswith("EcosystemRate.LimiterCore")
    if name.startswith("EcosystemBreaker."):
        return name.startswith("EcosystemBreaker.LimiterCore")
    if name.startswith("BreakerContention."):
        return name.startswith("BreakerContention.Limiter")
    if name.startswith("PartitionedContention."):
        return name.startswith("PartitionedContention.LimiterCore")
    return True


def read_baseline_label():
    env_file = root / "environment.txt"
    if env_file.is_file():
        for line in env_file.read_text(encoding="utf-8").splitlines():
            if line.startswith("baseline_ref="):
                return line.split("=", 1)[1].split(" ", 1)[0]
    return "baseline"


baseline_label = read_baseline_label()
runs = [read(f"{side}{n}") for side in ("baseline", "candidate") for n in (1, 2)]
if any(run.keys() != runs[0].keys() for run in runs):
    raise ValueError("unpaired measurements")
if not os.getenv("FILTER") and len(runs[0]) != 39:
    raise ValueError(f"incomplete paired suites: expected 39, got {len(runs[0])}")

print(f"## Paired performance audit ({baseline_label} → HEAD)\n")
print("Values are mean ns/op across two interleaved A-B-A-B runs. ± shows the larger individual "
      "BenchmarkDotNet 99.9% CI half-width. Negative deltas are faster.\n")
print(f"| Case | {baseline_label} (R1 / R2) | HEAD (R1 / R2) | Mean {baseline_label} → HEAD | Δ | B/op |")
print("|---|---:|---:|---:|---:|---:|")
failures = []
for name in runs[0]:
    a, b, c, d = [run[name] for run in runs]
    old, new = mean([a[0], b[0]]), mean([c[0], d[0]])
    allocated = ["/".join(sorted({x[2], y[2]})) for x, y in ((a, b), (c, d))]
    if is_limiter_core_case(name) and allocated[1] != "0 B":
        failures.append(name)
    print(f"| {name} | {a[0]:.2f} / {b[0]:.2f} | {c[0]:.2f} / {d[0]:.2f} | "
          f"{old:.2f} ± {max(a[1], b[1]):.2f} → {new:.2f} ± {max(c[1], d[1]):.2f} | "
          f"{(new / old - 1):+.1%} | {' → '.join(allocated)} |")

if (root / "ecosystem" / "results").is_dir():
    print("\n### Ecosystem comparison (.NET 10 libraries vs Limiter.Core HEAD)\n")
    print("| Case | Mean ns/op ± error | Allocated |")
    print("|---|---:|---:|")
    for name, (value, error, allocated) in read("ecosystem").items():
        print(f"| {name} | {value:.2f} ± {error:.2f} | {allocated} |")
        if is_limiter_core_case(name) and allocated != "0 B":
            failures.append(name)

if (root / "workloads" / "results").is_dir():
    print("\n### Candidate workloads\n\n| Case | ns/op ± error | Allocated |\n|---|---:|---:|")
    for name, (value, error, allocated) in read("workloads").items():
        print(f"| {name} | {value:.2f} ± {error:.2f} | {allocated} |")
        if is_limiter_core_case(name) and allocated != "0 B":
            failures.append(name)

if (root / "returning.csv").is_file():
    print("\nReturning clients with frozen time and one permit per client\n\n```csv")
    print((root / "returning.csv").read_text().strip())
    print("```")

if (root / "ecosystem-churn.csv").is_file():
    print("\nHigh-cardinality unique-IP churn & retained heap\n\n```csv")
    print((root / "ecosystem-churn.csv").read_text().strip())
    print("```")

if (root / "http").is_dir():
    print(f"\n### HTTP (Kestrel, Limiter.Proxy {baseline_label} & HEAD, and Microsoft YARP 2.3.0)\n")
    print("| Mode | RPS | P50 ms | P95 ms | P99 ms |\n|---|---:|---:|---:|---:|")
    for path in sorted((root / "http").glob("*.json")):
        metrics = json.loads(path.read_text())["metrics"]
        latency = metrics["latency_ms"]
        print(f"| {path.stem} | {metrics['requests_per_sec']:.0f} | {latency['p50']:.3f} | "
              f"{latency['p95']:.3f} | {latency['p99']:.3f} |")

if failures:
    sys.exit(f"Allocation regressions: {failures}")
