#!/usr/bin/env bash
# Inside the container (or any Linux with .NET 9): build, boot the game logic headless, play one random combat.
set -euo pipefail
cd "$(dirname "$0")/.."
[ -f _gamelib/sts2.dll ] || { echo "missing _gamelib/sts2.dll (copy the game's managed DLLs, see PROGRESS.md)"; exit 1; }
dotnet build sim/Sts2Sim.sln -c Release -v q --nologo
PROBE_MODE=one dotnet sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll | tail -2
mkdir -p .venv/bin; [ -e .venv/bin/python ] || ln -s "$(command -v python3)" .venv/bin/python
echo "smoke OK"
