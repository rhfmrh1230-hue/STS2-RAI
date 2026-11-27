#!/usr/bin/env bash
# Expert-iteration loop: search self-play -> featurize -> distil (policy) + TD(lambda) (value) -> export.
# Usage: tools/xit_loop.sh WORK_DIR INIT_MODEL_PT TEACHER_FEAT_DIR ITERS
# env: JOBS, SP_N (combats/process/iter), XIT_TAU, BUFFER (iterations of data to train on), EVAL_EVERY, EVAL_REPS, TRAIN_ARGS
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
W="$(realpath -m "$1")"; INIT="$(realpath "$2")"; TEACHER="$(realpath "$3")"; ITERS="$4"
JOBS="${JOBS:-$(( $(nproc) - 2 ))}"; SP_N="${SP_N:-40}"; XIT_TAU="${XIT_TAU:-0.01}"; BUFFER="${BUFFER:-3}"
EVAL_EVERY="${EVAL_EVERY:-5}"; EVAL_REPS="${EVAL_REPS:-2}"; TRAIN_ARGS="${TRAIN_ARGS:-}"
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
  raw="$W/raw_$it"; feat="$W/feat_$it"; rm -rf "$raw" "$feat"; mkdir -p "$raw"
  t0=$(date +%s)
  for k in $(seq 0 $((JOBS - 1))); do
    PROBE_MODE=xit NET_MODEL="$W/cur.onnx" SP_OUT="$raw" SP_N="$SP_N" SP_ITER="$it" XIT_TAU="$XIT_TAU" PROBE_SHARD="$k/$JOBS" \
      dotnet "$P" > "$raw/log_$k.txt" 2>&1 &
  done
  wait
  t1=$(date +%s)
  FEAT_IN="$raw" FEAT_OUT="$feat" PROBE_MODE=featurize dotnet "$P" > "$W/featurize.log" 2>&1
  # replay buffer: this and the previous BUFFER-1 iterations
  dirs=$(for j in $(seq $((it - BUFFER + 1)) $it); do [ -d "$W/feat_$j" ] && printf "%s," "$W/feat_$j"; done); dirs="${dirs%,}"
  old=$((it - BUFFER)); rm -rf "$W/feat_$old"
  wins=$(cat "$raw"/log_*.txt | grep -o 'won [0-9]*' | awk '{s+=$2} END {print s+0}')
  combats=$(cat "$raw"/log_*.txt | grep -o '[0-9]* combats' | awk '{s+=$1} END {print s+0}')
  stats=$(cd "$ROOT/ml" && "$PY" xit_train.py --data "$dirs" --vocab "$VOCAB" --init "$prev" --out "$W/model_$it.pt" $TRAIN_ARGS)
  t2=$(date +%s)
  echo "{\"iter\": $it, \"selfplay_win\": $(python3 -c "print($wins/max(1,$combats))"), \"combats\": $combats, \"selfplay_s\": $((t1 - t0)), \"update_s\": $((t2 - t1)), \"train\": $stats}" | tee -a "$W/log.jsonl"
  if [ $((it % EVAL_EVERY)) -eq 0 ]; then
    (cd "$ROOT/ml" && "$PY" export_onnx.py "$W/model_$it.pt" "$VOCAB" "$TEACHER" "$W/eval_$it.onnx" >/dev/null 2>&1)
    PROBE_SPLIT=test PROBE_REPS="$EVAL_REPS" NET_MODEL="$W/eval_$it.onnx" BOTS=net,netsearch "$ROOT/tools/bench_bots.sh" "$W/bench_$it.jsonl" > /dev/null 2>&1 || true
    echo "== eval iter $it (test split)" | tee -a "$W/eval.txt"
    python3 "$ROOT/tools/summarize_bench.py" "$W/bench_$it.jsonl" | sed -n 2,5p | tee -a "$W/eval.txt"
  fi
done
