#!/usr/bin/env bash
# Run the combat-bot benchmark over the user's run-history fights, sharded across processes.
# Usage: tools/bench_bots.sh [out.jsonl] ; env: JOBS (default nproc-2), BOTS, PROBE_BUILD, PROBE_LIMIT
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="${1:-$ROOT/_userdata/bench/bots_$(date +%Y%m%d-%H%M%S).jsonl}"
JOBS="${JOBS:-$(( $(nproc) - 2 ))}"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" PATH="$HOME/.dotnet:$PATH" PROBE_MODE=bots
mkdir -p "$(dirname "$OUT")"
P="$ROOT/sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll"
dotnet build "$ROOT/sim/Sts2Sim.sln" -c Release -v q --nologo >/dev/null
TMP="$(mktemp -d "${OUT%.jsonl}.parts.XXXX")"
for k in $(seq 0 $((JOBS - 1))); do
  PROBE_SHARD="$k/$JOBS" dotnet "$P" > "$TMP/$k.out" 2> "$TMP/$k.err" &
done
wait
# one file per process, merged afterwards (concurrent appends through pipes interleave mid-line)
cat "$TMP"/*.out | grep '^RESULT ' | sed 's/^RESULT //' > "$OUT"
rm -rf "$TMP"
echo "$OUT"
python3 "$ROOT/tools/summarize_bench.py" "$OUT"
