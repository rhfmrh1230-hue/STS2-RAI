#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
dotnet_bin="${DOTNET_BIN:-$HOME/.dotnet/dotnet}"
# the game's Windows data folder (any user name / Steam account); override with ADVISOR_STATE / LIVE_SOURCE_SAVE
game_data="$(ls -dt /mnt/c/Users/*/AppData/Roaming/SlayTheSpire2 2>/dev/null | head -1)"
# find the folder, not the file: the save only exists while a run is in progress
modded_dir="$(ls -dt "$game_data"/steam/*/modded/profile1/saves 2>/dev/null | head -1)"
export ADVISOR_STATE="${ADVISOR_STATE:-$game_data/rai_advisor/state.json}"
export NET_MODEL="${NET_MODEL:-$PWD/_userdata/loop/r2tf/policy.onnx}"
export LIVE_SOURCE_SAVE="${LIVE_SOURCE_SAVE:-$modded_dir/current_run.save}"
export ADVISOR_ORACLE_OUT="${ADVISOR_ORACLE_OUT:-$PWD/_userdata/live/modded}"
"$dotnet_bin" build sim/Sts2Sim.Probe -c Release -o _userdata/build_advisor -v q --nologo
LIVE_PROBE="$PWD/_userdata/build_advisor/Sts2Sim.Probe.dll" LIVE_NO_HTTP=1 python3 tools/live/watch.py &
watcher=$!
trap 'kill "$watcher" 2>/dev/null || true' EXIT
PROBE_MODE=advisor "$dotnet_bin" _userdata/build_advisor/Sts2Sim.Probe.dll
