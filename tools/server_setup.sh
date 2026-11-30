#!/usr/bin/env bash
# Set up this repository on a new Linux machine (see docs/HANDOVER.md).
#   tools/server_setup.sh                 download the private release assets with gh, then set everything up
#   tools/server_setup.sh --assets DIR    use archives already downloaded into DIR
# Env: SKIP_VENV=1 (keep an existing .venv / skip pip), TORCH_INDEX (pip index for torch), DOTNET (dotnet binary).
# Safe to re-run. It never overwrites an existing loop state with the archived one.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"; cd "$ROOT"
TAG=transfer-20261201
ASSETS="$ROOT/_userdata/transfer"
FILES=(gamelib_v0.111.1.tar.gz sts2rai_work_20261201.tar.gz sts2rai_traindata_20261201.tar.gz)
if [ "${1:-}" = "--assets" ]; then ASSETS="$(cd "$2" && pwd)"; fi

say() { printf '\n== %s\n' "$*"; }

DOTNET="${DOTNET:-$(command -v dotnet || true)}"
[ -n "$DOTNET" ] || DOTNET="$HOME/.dotnet/dotnet"
[ -x "$DOTNET" ] || { echo "missing .NET 9 SDK. Install: curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 9.0"; exit 1; }
"$DOTNET" --list-sdks | grep -q '^9\.' || { echo ".NET 9 SDK not found ($("$DOTNET" --list-sdks))"; exit 1; }
command -v python3 >/dev/null || { echo "missing python3 (3.10+)"; exit 1; }

say "release assets"
mkdir -p "$ASSETS"
for f in "${FILES[@]}"; do
  if [ ! -f "$ASSETS/$f" ]; then
    command -v gh >/dev/null || { echo "missing $f and no gh CLI. Install gh, run 'gh auth login', or use --assets DIR"; exit 1; }
    gh release download "$TAG" -p "$f" -D "$ASSETS"
  fi
done
(cd "$ASSETS" && sha256sum -c "$ROOT/docs/transfer_sha256.txt")

say "unpack (existing files are kept)"
for f in "${FILES[@]}"; do tar xzf "$ASSETS/$f" -C "$ROOT" --skip-old-files; done
[ -f _gamelib/sts2.dll ] || { echo "_gamelib/sts2.dll missing after unpack"; exit 1; }

if [ "${SKIP_VENV:-0}" != 1 ]; then
  say "python environment (.venv)"
  [ -x .venv/bin/python ] || python3 -m venv .venv
  if command -v nvidia-smi >/dev/null; then IDX="${TORCH_INDEX:-https://download.pytorch.org/whl/cu124}"
  else IDX="${TORCH_INDEX:-https://download.pytorch.org/whl/cpu}"; fi
  .venv/bin/python -m pip install -q --upgrade pip
  .venv/bin/python -m pip install -q torch==2.6.0 --index-url "$IDX"
  .venv/bin/python -m pip install -q numpy==2.2.6 onnx==1.23.2 onnxruntime==1.23.2 onnxscript==0.7.2
fi

say "build the simulator into _userdata/build_main"
"$DOTNET" build sim/Sts2Sim.Probe -c Release -o _userdata/build_main -v q --nologo

say "adapt the copied loop config and state to this machine"
python3 - "$ROOT" <<'EOF'
import json, os, sys
root = sys.argv[1]; auto = f"{root}/_userdata/loop/auto"; marker = f"{auto}/.adapted"
if os.path.exists(marker):
    print("already adapted (delete _userdata/loop/auto/.adapted to redo)"); sys.exit(0)
# the old machine's checkout path, taken from the copied config itself
old = json.load(open(f"{auto}/config.json"))["build"].split("/_userdata/")[0]
def load(p):  # the old machine's absolute paths -> this checkout
    return json.loads(open(p).read().replace(old, root))
build = f"{root}/_userdata/build_main/Sts2Sim.Probe.dll"
c = load(f"{auto}/config.json")
c.update(build=build, run_build=build, pause=True, cores=os.cpu_count())
c.setdefault("probe", {})["build"] = build
json.dump(c, open(f"{auto}/config.json", "w"), indent=1)
s = load(f"{auto}/state.json")
# process ids and running jobs belong to the old machine; cached evaluation outputs were not copied
s.update(jobs={}, teach=None, probes=[], pending_reports=[], a10_cache={})
for k in ("blocked", "teach_old", "bg_baseline", "collect_deadline", "collect_wmin", "collect_tick", "stop_time", "stragglers"):
    s.pop(k, None)
for k in ("dev_dir", "dev_build", "dev_split"):
    s["champion"].pop(k, None)
json.dump(s, open(f"{auto}/state.json", "w"), indent=1)
open(marker, "w").write(root + "\n")
print(f"config: cores={c['cores']}, loop paused; state: round {s['round']} {s['stage']}, champion {s['champion']['name']}")
EOF

say "smoke test: one random combat"
PROBE_MODE=one "$DOTNET" _userdata/build_main/Sts2Sim.Probe.dll | tail -3
say "done. Read docs/HANDOVER.md"
