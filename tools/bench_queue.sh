#!/usr/bin/env bash
# Run PROBE_MODE=bots over history fights with a dynamic work queue on all cores.
# usage: tools/bench_queue.sh OUT_DIR [JOBS]   (env passed through: BOTS, PROBE_HARD, PROBE_LIST, PROBE_BUILD, NET_MODEL, ...)
# Writes OUT_DIR/k.out, OUT_DIR/pids; returns immediately. Progress: tools/bench_progress.sh OUT_DIR TOTAL PCT
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
O="$(realpath -m "$1")"; J="${2:-$(nproc)}"
P="${PROBE_DLL:-$ROOT/_userdata/build_dev/Sts2Sim.Probe.dll}"
rm -rf "$O"; mkdir -p "$O"
export PROBE_MODE=bots PROBE_QUEUE="$O/queue" PROBE_BUILD="${PROBE_BUILD:-all}"
for k in $(seq 0 $((J - 1))); do
  (cd "$ROOT" && exec nohup "$HOME/.dotnet/dotnet" "$P" > "$O/$k.out" 2> "$O/$k.err") &
  echo $! >> "$O/pids"
done
echo "started $J workers -> $O"
