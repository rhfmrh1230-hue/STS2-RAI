#!/usr/bin/env bash
# One learning step of the oracle loop: snapshot the oracle decision data (files may still be written), featurize,
# fine-tune the combat net (policy = oracle's choices, value = oracle outcome: win + HP), export ONNX.
# usage: tools/oracle_round_train.sh OUT_DIR INIT_PT DATA_DIR[,DATA_DIR...] [EPOCHS]
# outputs: OUT_DIR/policy.onnx, OUT_DIR/value.onnx, OUT_DIR/model/{model_policy,model_value}.pt, OUT_DIR/train.log
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"; cd "$ROOT"
O="$(realpath -m "$1")"; INIT="$(realpath "$2")"; DATA="$3"; EP="${4:-8}"
P="${PROBE_DLL:-$ROOT/_userdata/build_dev2/Sts2Sim.Probe.dll}"; PY="$ROOT/.venv/bin/python"
VOCAB="$ROOT/_userdata/data/teach_v1_feat/vocab.json"
rm -rf "$O/snap" "$O/feat"; mkdir -p "$O/snap"
i=0; for d in ${DATA//,/ }; do cp -r "$d" "$O/snap/$i"; i=$((i+1)); done
PROBE_MODE=featurize FEAT_IN="$O/snap" FEAT_OUT="$O/feat" "$HOME/.dotnet/dotnet" "$P" 2>&1 | grep -E "samples" | tee "$O/train.log"
cp "$VOCAB" "$O/feat/vocab.json"
(cd ml && "$PY" train_imitation.py "$O/feat" "$VOCAB" "$O/model" --init "$INIT" --epochs "$EP" --lr "${LR:-1e-4}" --arch "${ARCH:-mlp}" --hard_w "${HARD_W:-1}") >> "$O/train.log" 2>&1
grep -E "^epoch|best:" "$O/train.log" | tail -3
"$PY" ml/export_onnx.py "$O/model/model_policy.pt" "$VOCAB" "$O/feat" "$O/policy.onnx" | tail -1
"$PY" ml/export_onnx.py "$O/model/model_value.pt" "$VOCAB" "$O/feat" "$O/value.onnx" | tail -1
