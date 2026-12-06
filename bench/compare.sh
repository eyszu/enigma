#!/usr/bin/env bash
# Runs the same wrk load against Enigma and CallMeJerry, one after the other, on your machine.
#   ./bench/compare.sh /path/to/callmejerry-main
# Both servers must expose GET /plaintext. Jerry: app.Get("/plaintext", static ctx => ctx.Write("Hello, World!"u8)).
set -euo pipefail
JERRY_DIR="${1:?usage: compare.sh <path-to-callmejerry>}"
CONN="${CONN:-128}"; DUR="${DUR:-15s}"; THREADS="${THREADS:-2}"
here="$(cd "$(dirname "$0")/.." && pwd)"

run() {  # name, command...
  local name="$1"; shift
  PORT=8080 "$@" >/dev/null 2>&1 & local pid=$!
  sleep 3
  wrk -t"$THREADS" -c"$CONN" -d3s http://127.0.0.1:8080/plaintext >/dev/null   # warm-up
  echo "== $name"; wrk -t"$THREADS" -c"$CONN" -d"$DUR" --latency http://127.0.0.1:8080/plaintext | grep -E "Requests/sec|99%"
  kill "$pid"; wait "$pid" 2>/dev/null || true
}

dotnet build "$here/bench/Enigma.Bench" -c Release -v q
run "Enigma" dotnet "$here/bench/Enigma.Bench/bin/Release/net8.0/Enigma.Bench.dll"
echo "Now start CallMeJerry yourself on :8080 with a /plaintext route and run:"
echo "  wrk -t$THREADS -c$CONN -d$DUR --latency http://127.0.0.1:8080/plaintext"
