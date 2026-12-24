#!/usr/bin/env bash
set -euo pipefail
out="$PWD/artifacts/audit"
base="$RUNNER_TEMP/limiter-baseline"
project=benchmarks/Limiter.Benchmarks
mkdir -p "$out"
git worktree add --detach "$base" v0.2.0
trap 'git worktree remove --force "$base"' EXIT
cp "$project"/*.cs "$base/$project/"
{
    lscpu
    taskset -p $$
    dotnet --info
    git rev-parse v0.2.0 HEAD
} | tee "$out/environment.txt"
dotnet build -c Release -warnaserror
(cd "$base" && dotnet build -c Release -warnaserror)
dotnet test -c Release --no-build --blame-hang-timeout 2m
run() {
    local dir=$1
    shift
    dotnet run --no-build -c Release --project "$project" -- --artifacts "$out/$dir" "$@" | tee "$out/$dir.log"
    grep -Eq 'executed benchmarks: [1-9]' "$out/$dir.log"
    if grep -q 'Benchmarks with issues:' "$out/$dir.log"; then exit 1; fi
}
filters=('*Contention.*' '*BreakerPath.*' '*HotPath.*')
if [[ ${FILTER:-} ]]; then filters=("$FILTER"); fi
for round in 1 2; do
    for side in baseline candidate; do
        (
            if [[ $side == baseline ]]; then cd "$base"; fi
            run "$side$round" --filter "${filters[@]}" --warmupCount 2 --iterationCount 5 --iterationTime 100
        )
    done
done
run workloads --filter '*Zipf*' '*ReturningClients*' '*DeniedHotKey*' '*FocusedCapacity*'
dotnet run --no-build -c Release --project "$project" -- --returns >"$out/returning.csv"
for side in baseline candidate; do
    (
        if [[ $side == baseline ]]; then cd "$base"; fi
        run "asm-$side" --filter '*BreakerPath.*' '*HotPath.*' --disasm --disasmDepth 4 \
            --warmupCount 2 --iterationCount 3 --invocationCount 2097152
        for suite in BreakerPath HotPath; do
            grep -q 'Total bytes of code' "$out/asm-$side/results/Limiter.Benchmarks.$suite-asm.md"
        done
    )
done
bash benchmarks/http/run.sh "$out/http"
python3 benchmarks/summary.py "$out" | tee "$out/summary.md" >>"$GITHUB_STEP_SUMMARY"
