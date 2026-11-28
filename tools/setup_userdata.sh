#!/usr/bin/env bash
# Copy the tracked userdata/ (run history, raw datasets, models, checkpoints) into the gitignored _userdata/ layout the
# tools and docs use, then (optionally) rebuild the featurized training tensors (several GB, not tracked).
# usage: tools/setup_userdata.sh [--featurize]
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"; cd "$ROOT"
mkdir -p _userdata/data _userdata/models _userdata/ckpt _userdata/history _userdata/results
cp -rn userdata/history/. _userdata/history/
cp -rn userdata/datasets/. _userdata/data/
cp -rn userdata/models/. _userdata/models/
cp -rn userdata/ckpt/. _userdata/ckpt/
cp -rn userdata/results/. _userdata/results/
echo "userdata copied into _userdata/ (history: _userdata/history -> use PROBE_HISTORY=$ROOT/_userdata/history)"
if [ "${1:-}" = "--featurize" ]; then
  P="$ROOT/sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll"
  for d in teach_v1 explore_v1 gauntlet_v1; do
    PROBE_MODE=featurize FEAT_IN=_userdata/data/$d FEAT_OUT=_userdata/data/${d}_feat dotnet "$P" | grep featurize
    cp _userdata/data/vocab.json _userdata/data/${d}_feat/vocab.json
  done
fi
