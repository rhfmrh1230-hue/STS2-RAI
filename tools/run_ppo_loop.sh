#!/usr/bin/env bash
# Run-level PPO loop (out-of-combat decisions; combat by a fixed combat net).
# Usage: tools/run_ppo_loop.sh WORK_DIR COMBAT_ONNX VOCAB ITERS ; env: JOBS, RUN_N, EVAL_EVERY, EVAL_N, RUN_ASC, PPO_ARGS
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
W="$(realpath -m "$1")"; COMBAT="$(realpath "$2")"; VOCAB="$(realpath "$3")"; ITERS="$4"
JOBS="${JOBS:-$(( $(nproc) - 2 ))}"; RUN_N="${RUN_N:-30}"; EVAL_EVERY="${EVAL_EVERY:-5}"; EVAL_N="${EVAL_N:-20}"
RUN_ASC="${RUN_ASC:-10}"; PPO_ARGS="${PPO_ARGS:-}"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" PATH="$HOME/.dotnet:$PATH"
P="$ROOT/sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll"; PY="$ROOT/.venv/bin/python"
mkdir -p "$W"
dotnet build "$ROOT/sim/Sts2Sim.sln" -c Release -v q --nologo >/dev/null
[ -f "$W/model_0.pt" ] || "$PY" "$ROOT/ml/run_ppo.py" init --vocab "$VOCAB" --out "$W/model_0.pt"

eval_policy() { # $1 tag, $2 policy, $3 run-model onnx (or empty)
  local out="$W/eval_$1"; rm -rf "$out"; mkdir -p "$out"
  for k in $(seq 0 $((JOBS - 1))); do
    PROBE_MODE=run NET_MODEL="$COMBAT" RUN_POLICY="$2" RUN_MODEL="$3" RUN_T=0 RUN_N="$EVAL_N" RUN_ASC="$RUN_ASC" SP_ITER=900 \
      PROBE_SHARD="$k/$JOBS" dotnet "$P" > "$out/$k.log" 2>&1 &
  done
  wait
  cat "$out"/*.log | grep '^RUNRESULT' | sed 's/^RUNRESULT //' > "$out/results.jsonl"
  python3 - "$out/results.jsonl" "$1" <<'PYEOF' | tee -a "$W/eval.txt"
import json, sys, collections
rs = [json.loads(l) for l in open(sys.argv[1])]
n = max(1, len(rs))
acts = collections.Counter(r["Act"] for r in rs)
print(f"[{sys.argv[2]}] runs {len(rs)} errors {sum(r['Error'] is not None for r in rs)} wins {sum(r['Won'] for r in rs)} "
      f"avg floor {sum(r['Floor'] for r in rs) / n:.2f} reached act2 {sum(r['Act'] >= 2 for r in rs) / n:.1%} act3 {sum(r['Act'] >= 3 for r in rs) / n:.1%}")
PYEOF
}

[ -f "$W/eval_baseline/results.jsonl" ] || eval_policy baseline simple ""
start=$(ls "$W"/model_*.pt | sed 's/.*model_\([0-9]*\).pt/\1/' | sort -n | tail -1)
for it in $(seq $((start + 1)) $((start + ITERS))); do
  prev="$W/model_$((it - 1)).pt"
  "$PY" "$ROOT/ml/run_ppo.py" export --vocab "$VOCAB" --init "$prev" --out "$W/cur.onnx" >/dev/null 2>&1
  raw="$W/raw"; rm -rf "$raw"; mkdir -p "$raw"
  t0=$(date +%s)
  for k in $(seq 0 $((JOBS - 1))); do
    PROBE_MODE=run NET_MODEL="$COMBAT" RUN_POLICY=net RUN_MODEL="$W/cur.onnx" RUN_T=1 RUN_N="$RUN_N" RUN_ASC="$RUN_ASC" \
      SP_OUT="$raw" SP_ITER="$it" PROBE_SHARD="$k/$JOBS" dotnet "$P" > "$raw/log_$k.txt" 2>&1 &
  done
  wait
  t1=$(date +%s)
  stats=$("$PY" "$ROOT/ml/run_ppo.py" update --vocab "$VOCAB" --data "$raw" --init "$prev" --out "$W/model_$it.pt" $PPO_ARGS)
  t2=$(date +%s)
  echo "{\"iter\": $it, \"selfplay_s\": $((t1 - t0)), \"update_s\": $((t2 - t1)), \"stats\": $stats}" | tee -a "$W/log.jsonl"
  if [ $((it % EVAL_EVERY)) -eq 0 ]; then
    "$PY" "$ROOT/ml/run_ppo.py" export --vocab "$VOCAB" --init "$W/model_$it.pt" --out "$W/eval_$it.onnx" >/dev/null 2>&1
    eval_policy "iter$it" net "$W/eval_$it.onnx"
  fi
done
