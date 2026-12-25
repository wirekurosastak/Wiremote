#!/usr/bin/env bash
# Starts a published server on a free port with a temporary folder and checks the basics.
# Usage: tools/smoke-test.sh <program>
set -euo pipefail
program=$(realpath "$1"); chmod +x "$program"
dir=$(mktemp -d); port=${SMOKE_PORT:-18970}
native=$dir; command -v cygpath > /dev/null && native=$(cygpath -w "$dir")
printf '{"discovery": false}' > "$dir/config.json"
"$program" serve --config-dir "$native" --data-dir "$native" --port "$port" > "$dir/log" 2>&1 & pid=$!
trap 'kill $pid 2>/dev/null || true; wait $pid 2>/dev/null || true; rm -rf "$dir"' EXIT
for _ in $(seq 100); do grep -q "running on port" "$dir/log" && break; sleep 0.2; done
fail() { echo "FAILED: $1"; cat "$dir/log"; exit 1; }
grep -q "running on port $port" "$dir/log" || fail "it did not start"
get() { curl -sk --max-time 20 "$@"; }
get "https://127.0.0.1:$port/" | grep -q flutter_bootstrap.js || fail "no web UI"
for f in main.dart.js canvaskit/canvaskit.wasm assets/fonts/Roboto-Regular.ttf assets/AssetManifest.bin.json; do
    [ "$(get -o /dev/null -w '%{http_code}' "https://127.0.0.1:$port/$f")" = 200 ] || fail "$f is missing"
done
[ "$(get -o /dev/null -w '%{http_code}' "https://127.0.0.1:$port/api/thumbnail")" = 401 ] || fail "the API is open"
"$program" status --config-dir "$native" --data-dir "$native" | grep -q "Fingerprint" || fail "the command line cannot reach it"
echo "ok  $(basename "$program") $("$program" version)"
