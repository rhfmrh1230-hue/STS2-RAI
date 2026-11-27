#!/usr/bin/env bash
# Joint run + combat self-play. Each iteration: runs with sampled run decisions AND sampled combat decisions,
# then a run-net PPO update and a combat-net PPO update (on the combats that occurred in those runs).
# Usage: tools/joint_loop.sh WORK_DIR RUN_INIT_PT COMBAT_INIT_PT TEACHER_FEAT_DIR ITERS
# env: JOBS, RUN_N, EVAL_EVERY, EVAL_N, RUN_ASC, COMBAT_ARGS, RUN_ARGS
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
W="$(realpath -m "$1")"; RUN_INIT="$(realpath "$2")"; COMBAT_INIT="$(realpath "$3")"; TEACHER="$(realpath "$4")"; ITERS="$5"
JOBS="${JOBS:-$(( $(nproc) - 2 ))}"; RUN_N="${RUN_N:-30}"; EVAL_EVERY="${EVAL_EVERY:-5}"; EVAL_N="${EVAL_N:-20}"; RUN_ASC="${RUN_ASC:-10}"
COMBAT_ARGS="${COMBAT_ARGS:---lr 1e-4 --imit 0.03 --epochs 3 --max_kl 0.03}"; RUN_ARGS="${RUN_ARGS:-}"
VOCAB="$TEACHER/vocab.json"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" PATH="$HOME/.dotnet:$PATH"
P="$ROOT/sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll"; PY="$ROOT/.venv/bin/python"
mkdir -p "$W"
dotnet build "$ROOT/sim/Sts2Sim.sln" -c Release -v q --nologo >/dev/null
[ -f "$W/run_0.pt" ] || cp "$RUN_INIT" "$W/run_0.pt"
[ -f "$W/combat_0.pt" ] || cp "$COMBAT_INIT" "$W/combat_0.pt"

eval_now() { # $1 tag
  local out="$W/eval_$1"; rm -rf "$out"; mkdir -p "$out"
  for k in $(seq 0 $((JOBS - 1))); do
    PROBE_MODE=run NET_MODEL="$W/combat_cur.onnx" RUN_POLICY=net RUN_MODEL="$W/run_cur.onnx" RUN_T=0 RUN_N="$EVAL_N" RUN_ASC="$RUN_ASC" \
      SP_ITER=900 PROBE_SHARD="$k/$JOBS" dotnet "$P" > "$out/$k.log" 2>&1 &
  done
  wait
  cat "$out"/*.log | grep '^RUNRESULT' | sed 's/^RUNRESULT //' > "$out/results.jsonl"
  python3 - "$out/results.jsonl" "$1" <<'PYEOF' | tee -a "$W/eval.txt"
import json, sys, collections
rs = [json.loads(l) for l in open(sys.argv[1])]
n = max(1, len(rs))
kb = collections.Counter(('boss' if 'BOSS' in (r['KilledBy'] or '') else 'elite' if 'ELITE' in (r['KilledBy'] or '') else 'other') for r in rs if not r['Won'])
print(f"[{sys.argv[2]}] runs {len(rs)} errors {sum(r['Error'] is not None for r in rs)} wins {sum(r['Won'] for r in rs)} "
      f"avg floor {sum(r['Floor'] for r in rs) / n:.2f} act2 {sum(r['Act'] >= 2 for r in rs) / n:.1%} act3 {sum(r['Act'] >= 3 for r in rs) / n:.1%} "
      f"combat win {sum(r['CombatsWon'] for r in rs) / max(1, sum(r['Combats'] for r in rs)):.1%} deaths {dict(kb)}")
PYEOF
}

start=$(ls "$W"/run_*.pt | sed 's/.*run_\([0-9]*\).pt/\1/' | sort -n | tail -1)
for it in $(seq $((start + 1)) $((start + ITERS))); do
  pr="$W/run_$((it - 1)).pt"; pc="$W/combat_$((it - 1)).pt"
  "$PY" "$ROOT/ml/run_ppo.py" export --vocab "$VOCAB" --init "$pr" --out "$W/run_cur.onnx" >/dev/null 2>&1
  (cd "$ROOT/ml" && "$PY" export_onnx.py "$pc" "$VOCAB" "$TEACHER" "$W/combat_cur.onnx" >/dev/null 2>&1)
  if [ $(( (it - 1) % EVAL_EVERY )) -eq 0 ]; then eval_now "iter$((it - 1))"; fi
  raw="$W/raw"; rm -rf "$raw" "$W/combat_feat"; mkdir -p "$raw"
  t0=$(date +%s)
  for k in $(seq 0 $((JOBS - 1))); do
    PROBE_MODE=run NET_MODEL="$W/combat_cur.onnx" RUN_POLICY=net RUN_MODEL="$W/run_cur.onnx" RUN_T=1 COMBAT_T=1 RUN_N="$RUN_N" \
      RUN_ASC="$RUN_ASC" SP_OUT="$raw" SP_ITER="$it" PROBE_SHARD="$k/$JOBS" dotnet "$P" > "$raw/log_$k.txt" 2>&1 &
  done
  wait
  t1=$(date +%s)
  rstats=$("$PY" "$ROOT/ml/run_ppo.py" update --vocab "$VOCAB" --data "$raw" --init "$pr" --out "$W/run_$it.pt" $RUN_ARGS)
  FEAT_IN="$raw/combat" FEAT_OUT="$W/combat_feat" PROBE_MODE=featurize dotnet "$P" > "$W/featurize.log" 2>&1
  cstats=$(cd "$ROOT/ml" && "$PY" ppo.py --sp "$W/combat_feat" --teacher "$TEACHER" --vocab "$VOCAB" --init "$pc" --out "$W/combat_$it.pt" $COMBAT_ARGS)
  t2=$(date +%s)
  echo "{\"iter\": $it, \"selfplay_s\": $((t1 - t0)), \"update_s\": $((t2 - t1)), \"run\": $rstats, \"combat\": $cstats}" >> "$W/log.jsonl"
  echo "iter $it done ($((t1 - t0))s + $((t2 - t1))s)"
done
"$PY" "$ROOT/ml/run_ppo.py" export --vocab "$VOCAB" --init "$W/run_$((start + ITERS)).pt" --out "$W/run_cur.onnx" >/dev/null 2>&1
(cd "$ROOT/ml" && "$PY" export_onnx.py "$W/combat_$((start + ITERS)).pt" "$VOCAB" "$TEACHER" "$W/combat_cur.onnx" >/dev/null 2>&1)
eval_now "iter$((start + ITERS))"
