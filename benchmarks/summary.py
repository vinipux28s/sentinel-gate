import csv
import json
import os
import sys
from pathlib import Path
from statistics import mean

root = Path(sys.argv[1])


def nanoseconds(value):
    number, unit = value.split()
    return float(number.replace(",", "")) * {"ns": 1, "μs": 1000, "µs": 1000, "ms": 1e6}[unit]


def read(run):
    rows = {}
    for path in sorted((root / run / "results").glob("*-report.csv")):
        suite = path.name.split(".")[2].removesuffix("-report")
        with path.open(encoding="utf-8-sig") as file:
            for row in csv.DictReader(file):
                params = " ".join(f"{p}={row[p]}" for p in
                                  ("Algorithm", "Threads", "Uniform", "Denied", "DeniedPercent", "Capacity", "Keys")
                                  if p in row)
                name = f"{suite}.{row['Method']} {params}".strip()
                if name in rows:
                    raise ValueError(f"duplicate {name}")
                rows[name] = nanoseconds(row["Mean"]), nanoseconds(row["Error"]), row["Allocated"]
    if not rows:
        raise ValueError(f"missing results for {run}")
    return rows


runs = [read(f"{side}{n}") for side in ("baseline", "candidate") for n in (1, 2)]
if any(run.keys() != runs[0].keys() for run in runs):
    raise ValueError("unpaired measurements")
if not os.getenv("FILTER") and len(runs[0]) != 42:
    raise ValueError("incomplete paired suites")

print("## Paired performance audit\n")
print("Values are mean ns/op across two runs. ± shows the larger individual BenchmarkDotNet error, "
      "not a pooled confidence interval. Negative deltas are faster.\n")
print("| Case | v0.2.0 | HEAD | Δ | B/op baseline → HEAD |")
print("|---|---:|---:|---:|---:|")
failures = []
for name in runs[0]:
    a, b, c, d = [run[name] for run in runs]
    old, new = mean([a[0], b[0]]), mean([c[0], d[0]])
    allocated = ["/".join(sorted({x[2], y[2]})) for x, y in ((a, b), (c, d))]
    if not name.startswith(("HotPath.Framework", "HotPath.Locked")) and allocated[1] != "0 B":
        failures.append(name)
    print(f"| {name} | {old:.2f} ± {max(a[1], b[1]):.2f} | {new:.2f} ± {max(c[1], d[1]):.2f} "
          f"| {(new / old - 1):+.1%} | {' → '.join(allocated)} |")

print("\n### Candidate workloads\n\n| Case | ns/op ± error | Allocated |\n|---|---:|---:|")
for name, (value, error, allocated) in read("workloads").items():
    print(f"| {name} | {value:.2f} ± {error:.2f} | {allocated} |")
    if allocated != "0 B":
        failures.append(name)
print("\nReturning clients with frozen time and one permit per client\n\n```csv")
print((root / "returning.csv").read_text().strip())
print("```\n\n### HTTP\n\n| Mode | RPS | P50 ms | P95 ms | P99 ms |\n|---|---:|---:|---:|---:|")
for path in sorted((root / "http").glob("*.json")):
    metrics = json.loads(path.read_text())["metrics"]
    latency = metrics["latency_ms"]
    print(f"| {path.stem} | {metrics['requests_per_sec']:.0f} | {latency['p50']} | "
          f"{latency['p95']} | {latency['p99']} |")
if failures:
    sys.exit(f"Allocation regressions: {failures}")
