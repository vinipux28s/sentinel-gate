#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
out=${1:-artifacts/http}
base_dir=${BASELINE_DIR:-}
base_label=${BASELINE_LABEL:-baseline}
base_label=${base_label//[^A-Za-z0-9._-]/-}
dotnet_bin=${DOTNET:-dotnet}
mkdir -p "$out"
tmp=$(mktemp -d)
proxy=
server=
multiip_pids=()
cleanup() {
    for pid in "${multiip_pids[@]}" "$proxy" "$server"; do
        if [[ $pid ]] && kill -0 "$pid" 2>/dev/null; then
            kill "$pid"
            wait "$pid" 2>/dev/null || true
        fi
    done
    rm -rf "$tmp"
}
trap cleanup EXIT
case $(uname -m) in
    x86_64) arch=amd64; hash=85c6eb98066b8c8bd513b2dd96fafd8f9863249ea653606bae1ca2e3a75c43d2 ;;
    aarch64) arch=arm64; hash=0b360c858f6277a5fca691d38adbd2dbc8c344d049ddf1a12fee8a762351ea24 ;;
    *) exit 2 ;;
esac
curl -fsSL --retry 3 "https://github.com/hatoo/oha/releases/download/v1.17.0/oha-linux-$arch" -o "$tmp/oha"
echo "$hash  $tmp/oha" | sha256sum -c -
chmod +x "$tmp/oha"
"$dotnet_bin" build benchmarks/http -c Release -warnaserror
"$dotnet_bin" build src/Limiter.Proxy -c Release -warnaserror
if [[ -n "$base_dir" && -d "$base_dir/src/Limiter.Proxy" ]]; then
    (cd "$base_dir" && "$dotnet_bin" build src/Limiter.Proxy -c Release -warnaserror)
fi
load=()
host=()
oha_threads=()
cpus=$(nproc)
if (( cpus >= 4 )); then
    half=$((cpus / 2))
    load=(taskset -c "0-$((half - 1))")
    host=(taskset -c "$half-$((cpus - 1))")
    oha_threads=(--worker-threads "$half")
elif (( cpus >= 2 )); then
    load=(taskset -c 0)
    host=(taskset -c "1-$((cpus - 1))")
    oha_threads=(--worker-threads 1)
fi
export Logging__LogLevel__Default=Warning
up=http://127.0.0.1:5182
gate=http://127.0.0.1:5183
ready() {
    for attempt in {1..100}; do
        kill -0 "$1"
        if curl -fs "$2" >/dev/null; then return; fi
        sleep 0.1
    done
    return 1
}
measure() {
    local mode=$1 url=$2 status=$3 file
    for test in fixed saturation; do
        local rate=()
        if [[ $test == fixed ]]; then rate=(-q "${QPS:-1000}" --latency-correction); fi
        file="$out/$mode-$test.json"
        "${load[@]}" "$tmp/oha" --no-tui --output-format json "${oha_threads[@]}" -c 32 -w -z "${DURATION:-6s}" "${rate[@]}" "$url" >"$file"
        jq -e --arg code "$status" '(.errorDistribution == {}) and (.statusCodeDistribution | keys == [$code]) and (.metrics.latency_ms.p99 != null)' "$file" >/dev/null
        jq -r --arg label "$mode-$test" '[$label,.metrics.requests_per_sec, (.metrics.latency_ms | .p50,.p95,.p99)] | @tsv' "$file"
    done
}
measure_multiip() {
    local mode=$1 url=$2 status=$3 clients=${MULTI_IP_CLIENTS:-8}
    local per_conn=$((32 / clients))
    if (( per_conn < 1 )); then per_conn=1; fi
    local per_qps=$((${QPS:-1000} / clients))
    if (( per_qps < 1 )); then per_qps=1; fi
    for test in fixed saturation; do
        local rate=()
        if [[ $test == fixed ]]; then rate=(-q "$per_qps" --latency-correction); fi
        local files=()
        multiip_pids=()
        for ((i = 1; i <= clients; i++)); do
            local part="$tmp/$mode-$test-$i.json"
            files+=("$part")
            "${load[@]}" "$tmp/oha" --no-tui --output-format json --worker-threads 1 \
                -c "$per_conn" -w -z "${DURATION:-6s}" "${rate[@]}" \
                -H "X-Forwarded-For: 198.51.100.$i" "$url" >"$part" &
            multiip_pids+=("$!")
        done
        for pid in "${multiip_pids[@]}"; do wait "$pid"; done
        multiip_pids=()
        for part in "${files[@]}"; do
            jq -e --arg code "$status" '(.errorDistribution == {}) and (.statusCodeDistribution | keys == [$code]) and (.metrics.latency_ms.p99 != null)' "$part" >/dev/null
        done
        local merged="$out/$mode-$test.json"
        jq -s '
          {
            metrics: {
              requests_per_sec: (map(.metrics.requests_per_sec) | add),
              latency_ms: {
                p50: ((((map(.metrics.latency_ms.p50) | add) / length) * 1000 | round) / 1000),
                p95: (map(.metrics.latency_ms.p95) | max),
                p99: (map(.metrics.latency_ms.p99) | max)
              }
            }
          }' "${files[@]}" >"$merged"
        jq -r --arg label "$mode-$test" '[$label,.metrics.requests_per_sec, (.metrics.latency_ms | .p50,.p95,.p99)] | @tsv' "$merged"
    done
}
"${host[@]}" "$dotnet_bin" benchmarks/http/bin/Release/net10.0/Upstream.dll --urls "$up" &
server=$!
ready "$server" "$up/"
measure direct "$up/" 200
measure inproc "$up/limited" 200
measure inproc-aspnet "$up/limited-aspnet" 200

if [[ -n "$base_dir" && -f "$base_dir/src/Limiter.Proxy/bin/Release/net10.0/Limiter.Proxy.dll" ]]; then
    for mode in admitted denied; do
        limit=65535 period=00:00:00.001 status=200
        if [[ $mode == denied ]]; then limit=1 period=01:00:00 status=429; fi
        Proxy__Upstream=$up Proxy__Rate__Limit=$limit Proxy__Rate__Period=$period \
            "${host[@]}" "$dotnet_bin" "$base_dir/src/Limiter.Proxy/bin/Release/net10.0/Limiter.Proxy.dll" --urls "$gate" &
        proxy=$!
        ready "$proxy" "$gate/healthz"
        curl -fsS "$gate/" >/dev/null || true
        measure "${mode}-${base_label}" "$gate/" "$status"
        kill "$proxy"
        wait "$proxy" 2>/dev/null || true
        proxy=
    done
fi

for mode in admitted denied; do
    limit=65535 period=00:00:00.001 status=200
    if [[ $mode == denied ]]; then limit=1 period=01:00:00 status=429; fi
    Proxy__Upstream=$up Proxy__Rate__Limit=$limit Proxy__Rate__Period=$period \
        "${host[@]}" "$dotnet_bin" src/Limiter.Proxy/bin/Release/net10.0/Limiter.Proxy.dll --urls "$gate" &
    proxy=$!
    ready "$proxy" "$gate/healthz"
    curl -fsS "$gate/" >/dev/null || true
    measure "$mode" "$gate/" "$status"
    if [[ $mode == admitted ]]; then
        measure admitted-stream "$gate/stream" 200
    fi
    kill "$proxy"
    wait "$proxy" 2>/dev/null || true
    proxy=
done

Proxy__Upstream=$up Proxy__TrustedProxies__0=127.0.0.1 Proxy__Rate__Limit=65535 Proxy__Rate__Period=00:00:00.001 \
    Proxy__MetricsCacheDuration=00:00:00 \
    "${host[@]}" "$dotnet_bin" src/Limiter.Proxy/bin/Release/net10.0/Limiter.Proxy.dll --urls "$gate" &
proxy=$!
ready "$proxy" "$gate/healthz"
curl -fsS -H "X-Forwarded-For: 198.51.100.1" "$gate/" >/dev/null || true
measure_multiip multiip-admitted "$gate/" 200
active_keys=$(curl -fsS "$gate/metrics" | jq -er '.activeKeys')
if (( active_keys < ${MULTI_IP_CLIENTS:-8} )); then
    echo "Expected at least ${MULTI_IP_CLIENTS:-8} active client keys, got $active_keys" >&2
    exit 1
fi
kill "$proxy"
wait "$proxy" 2>/dev/null || true
proxy=

for mode in admitted denied; do
    limit=65535 period=00:00:00.001 status=200
    if [[ $mode == denied ]]; then limit=1 period=01:00:00 status=429; fi
    YARP_UPSTREAM=$up YARP_LIMIT=$limit YARP_PERIOD=$period \
        "${host[@]}" "$dotnet_bin" benchmarks/http/bin/Release/net10.0/Upstream.dll --urls "$gate" &
    proxy=$!
    ready "$proxy" "$gate/healthz"
    curl -fsS "$gate/" >/dev/null || true
    measure "yarp-${mode}" "$gate/" "$status"
    kill "$proxy"
    wait "$proxy" 2>/dev/null || true
    proxy=
done
