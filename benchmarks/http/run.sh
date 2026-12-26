#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
out=${1:-artifacts/http}
base_dir=${BASELINE_DIR:-}
mkdir -p "$out"
tmp=$(mktemp -d)
proxy=
server=
cleanup() {
    for pid in "$proxy" "$server"; do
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
dotnet build benchmarks/http -c Release -warnaserror
dotnet build src/Limiter.Proxy -c Release -warnaserror
if [[ -n "$base_dir" && -d "$base_dir/src/Limiter.Proxy" ]]; then
    (cd "$base_dir" && dotnet build src/Limiter.Proxy -c Release -warnaserror)
fi
load=()
host=()
if (( $(nproc) >= 2 )); then
    load=(taskset -c 0)
    host=(taskset -c "1-$(($(nproc)-1))")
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
        "${load[@]}" "$tmp/oha" --no-tui --output-format json -c 32 -w -z "${DURATION:-6s}" "${rate[@]}" "$url" >"$file"
        jq -e --arg code "$status" '(.errorDistribution == {}) and (.statusCodeDistribution | keys == [$code]) and (.metrics.latency_ms.p99 != null)' "$file" >/dev/null
        jq -r --arg label "$mode-$test" '[$label,.metrics.requests_per_sec, (.metrics.latency_ms | .p50,.p95,.p99)] | @tsv' "$file"
    done
}
"${host[@]}" dotnet benchmarks/http/bin/Release/net10.0/Upstream.dll --urls "$up" &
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
            "${host[@]}" dotnet "$base_dir/src/Limiter.Proxy/bin/Release/net10.0/Limiter.Proxy.dll" --urls "$gate" &
        proxy=$!
        ready "$proxy" "$gate/healthz"
        curl -fsS "$gate/" >/dev/null || true
        measure "${mode}-v020" "$gate/" "$status"
        kill "$proxy"
        wait "$proxy" 2>/dev/null || true
        proxy=
    done
fi

for mode in admitted denied; do
    limit=65535 period=00:00:00.001 status=200
    if [[ $mode == denied ]]; then limit=1 period=01:00:00 status=429; fi
    Proxy__Upstream=$up Proxy__Rate__Limit=$limit Proxy__Rate__Period=$period \
        "${host[@]}" dotnet src/Limiter.Proxy/bin/Release/net10.0/Limiter.Proxy.dll --urls "$gate" &
    proxy=$!
    ready "$proxy" "$gate/healthz"
    curl -fsS "$gate/" >/dev/null || true
    measure "$mode" "$gate/" "$status"
    kill "$proxy"
    wait "$proxy" 2>/dev/null || true
    proxy=
done

for mode in admitted denied; do
    limit=65535 period=00:00:00.001 status=200
    if [[ $mode == denied ]]; then limit=1 period=01:00:00 status=429; fi
    YARP_UPSTREAM=$up YARP_LIMIT=$limit YARP_PERIOD=$period \
        "${host[@]}" dotnet benchmarks/http/bin/Release/net10.0/Upstream.dll --urls "$gate" &
    proxy=$!
    ready "$proxy" "$gate/healthz"
    curl -fsS "$gate/" >/dev/null || true
    measure "yarp-${mode}" "$gate/" "$status"
    kill "$proxy"
    wait "$proxy" 2>/dev/null || true
    proxy=
done
