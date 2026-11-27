#!/usr/bin/env bash
# PPO self-play loop. Usage: tools/ppo_loop.sh WORK_DIR INIT_MODEL_PT TEACHER_FEAT_DIR ITERS
# env: JOBS, SP_N (combats per process per iteration), EVAL_EVERY
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
W="$(realpath -m "$1")"; INIT="$(realpath "$2")"; TEACHER="$(realpath "$3")"; ITERS="$4"
JOBS="${JOBS:-$(( $(nproc) - 2 ))}"; SP_N="${SP_N:-40}"; EVAL_EVERY="${EVAL_EVERY:-5}"; EVAL_REPS="${EVAL_REPS:-1}"
PPO_ARGS="${PPO_ARGS:-}"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" PATH="$HOME/.dotnet:$PATH"
P="$ROOT/sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll"
PY="$ROOT/.venv/bin/python"; VOCAB="$TEACHER/vocab.json"
mkdir -p "$W"
dotnet build "$ROOT/sim/Sts2Sim.sln" -c Release -v q --nologo >/dev/null
[ -f "$W/model_0.pt" ] || cp "$INIT" "$W/model_0.pt"
start=$(ls "$W"/model_*.pt | sed 's/.*model_\([0-9]*\).pt/\1/' | sort -n | tail -1)
for it in $(seq $((start + 1)) $((start + ITERS))); do
  prev="$W/model_$((it - 1)).pt"
  (cd "$ROOT/ml" && "$PY" export_onnx.py "$prev" "$VOCAB" "$TEACHER" "$W/cur.onnx" >/dev/null 2>&1)
  rm -rf "$W/sp" "$W/sp_feat"; mkdir -p "$W/sp"
  t0=$(date +%s)
  for k in $(seq 0 $((JOBS - 1))); do
    PROBE_MODE=selfplay NET_MODEL="$W/cur.onnx" SP_OUT="$W/sp" SP_N="$SP_N" SP_ITER="$it" PROBE_SHARD="$k/$JOBS" \
      dotnet "$P" > "$W/sp/log_$k.txt" 2>&1 &
  done
  wait
  t1=$(date +%s)
  FEAT_IN="$W/sp" FEAT_OUT="$W/sp_feat" PROBE_MODE=featurize dotnet "$P" > "$W/featurize.log" 2>&1
  stats=$(cd "$ROOT/ml" && "$PY" ppo.py --sp "$W/sp_feat" --teacher "$TEACHER" --vocab "$VOCAB" --init "$prev" --out "$W/model_$it.pt" $PPO_ARGS)
  t2=$(date +%s)
  echo "{\"iter\": $it, \"selfplay_s\": $((t1 - t0)), \"update_s\": $((t2 - t1)), \"stats\": $stats}" | tee -a "$W/log.jsonl"
  if [ $((it % EVAL_EVERY)) -eq 0 ]; then
    (cd "$ROOT/ml" && "$PY" export_onnx.py "$W/model_$it.pt" "$VOCAB" "$TEACHER" "$W/eval_$it.onnx" >/dev/null 2>&1)
    PROBE_SPLIT=test PROBE_REPS="$EVAL_REPS" NET_MODEL="$W/eval_$it.onnx" BOTS=net "$ROOT/tools/bench_bots.sh" "$W/bench_$it.jsonl" > /dev/null 2>&1 || true
    echo "== eval iter $it (test split)" | tee -a "$W/eval.txt"
    python3 "$ROOT/tools/summarize_bench.py" "$W/bench_$it.jsonl" test | sed -n 2,4p | tee -a "$W/eval.txt"
  fi
done
