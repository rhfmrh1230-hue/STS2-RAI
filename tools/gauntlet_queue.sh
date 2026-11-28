#!/usr/bin/env bash
# Gauntlet over a history dir with a dynamic run queue on all cores.
# usage: tools/gauntlet_queue.sh BOT HISTORY_DIR OUT_DIR [TEACH_DIR] [JOBS]   -> returns immediately; pids in OUT_DIR/pids
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
B=$1; H="$(realpath "$2")"; O="$(realpath -m "$3")"; T="${4:-}"; J="${5:-$(nproc)}"
P="${PROBE_DLL:-$ROOT/_userdata/build_dev/Sts2Sim.Probe.dll}"
rm -rf "$O"; mkdir -p "$O"
for k in $(seq 0 $((J - 1))); do
  (cd "$ROOT" && env PROBE_MODE=gauntlet BOTS="$B" PROBE_HISTORY="$H" PROBE_QUEUE="$O/queue" PROBE_BUILD="${PROBE_BUILD:-all}" \
     ${T:+TEACH_OUT=$T} nohup "$HOME/.dotnet/dotnet" "$P" > "$O/$k.out" 2> "$O/$k.err") &
  echo $! >> "$O/pids"
done
echo "started $J workers -> $O"
