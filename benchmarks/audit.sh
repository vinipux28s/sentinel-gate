#!/usr/bin/env bash
set -euo pipefail
out="$PWD/artifacts/audit"
base="${RUNNER_TEMP:-/tmp}/limiter-baseline-$$"
baseline_ref="${BASELINE_REF:-v0.2.1}"
dotnet_bin="${DOTNET:-dotnet}"
project=benchmarks/Limiter.Benchmarks
mkdir -p "$out"
git worktree add --detach "$base" "$baseline_ref"
trap 'git worktree remove --force "$base" 2>/dev/null || true' EXIT
cp "$project"/*.cs "$project"/*.csproj "$base/$project/"
{
    echo "baseline_ref=$baseline_ref ($(git rev-parse "$baseline_ref"))"
    echo "candidate_sha=$(git rev-parse HEAD)"
    date -u +"timestamp=%Y-%m-%dT%H:%M:%SZ"
    lscpu
    taskset -p $$ || true
    "$dotnet_bin" --info
} | tee "$out/environment.txt"
"$dotnet_bin" restore
"$dotnet_bin" build -c Release --no-restore -warnaserror
(cd "$base" && "$dotnet_bin" restore && "$dotnet_bin" build -c Release --no-restore -warnaserror)
"$dotnet_bin" test -c Release --no-build --blame-hang-timeout 2m
run() {
    local dir=$1
    shift
    "$dotnet_bin" run --no-build -c Release --project "$project" -- --artifacts "$out/$dir" "$@" | tee "$out/$dir.log"
    grep -Eq 'executed benchmarks: [1-9]' "$out/$dir.log"
    if grep -q 'Benchmarks with issues:' "$out/$dir.log"; then exit 1; fi
}
filters=('*.Contention.*' '*.BreakerPath.*' '*.HotPath.*' '*.MidBurst.*')
if [[ ${FILTER:-} ]]; then filters=("$FILTER"); fi
for round in 1 2; do
    for side in baseline candidate; do
        (
            if [[ $side == baseline ]]; then cd "$base"; fi
            run "$side$round" --filter "${filters[@]}" --warmupCount 3 --iterationCount 7 --iterationTime 150
        )
    done
done
if [[ -z ${FILTER:-} ]]; then
    run ecosystem --filter '*.EcosystemRate.*' '*.EcosystemBreaker.*' '*.BreakerContention.*' '*.PartitionedContention.*' \
        --iterationTime 100
    run workloads --filter '*.FocusedTraffic.*' '*.Zipf.*' '*.KeyChurn.*' '*.ReturningClients.*' '*.DeniedHotKey.*' '*.FocusedCapacity.*'
    "$dotnet_bin" run --no-build -c Release --project "$project" -- --returns >"$out/returning.csv"
    "$dotnet_bin" run --no-build -c Release --project "$project" -- --ecosystem-churn >"$out/ecosystem-churn.csv"
    for side in baseline candidate; do
        (
            if [[ $side == baseline ]]; then cd "$base"; fi
            run "asm-$side" --filter '*.BreakerPath.*' '*.HotPath.*' --disasm --disasmDepth 4 \
                --warmupCount 2 --iterationCount 3 --invocationCount 2097152
            for suite in BreakerPath HotPath; do
                grep -q 'Total bytes of code' "$out/asm-$side/results/Limiter.Benchmarks.$suite-asm.md"
            done
        )
    done
    BASELINE_DIR="$base" BASELINE_LABEL="$baseline_ref" bash benchmarks/http/run.sh "$out/http"
fi
python3 benchmarks/summary.py "$out" | tee "$out/summary.md" >>"${GITHUB_STEP_SUMMARY:-/dev/null}"
