#!/usr/bin/env bash
# Generate imitation data in parallel. Usage: tools/gen_data.sh OUT_DIR ; env: JOBS, GEN_BOT, GEN_REPS, PROBE_LIMIT
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="${1:?out dir}"
JOBS="${JOBS:-$(( $(nproc) - 2 ))}"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" PATH="$HOME/.dotnet:$PATH" PROBE_MODE=gen GEN_OUT="$OUT"
P="$ROOT/sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll"
dotnet build "$ROOT/sim/Sts2Sim.sln" -c Release -v q --nologo >/dev/null
mkdir -p "$OUT"
GEN_VOCAB="$OUT/vocab.json" PROBE_MODE=vocab dotnet "$P" >/dev/null 2>&1
for k in $(seq 0 $((JOBS - 1))); do
  PROBE_SHARD="$k/$JOBS" dotnet "$P" > "$OUT/log_$k.txt" 2> "$OUT/err_$k.txt" &
done
wait
grep -h '^\[gen\] done' "$OUT"/log_*.txt
