#!/usr/bin/env bash
# Pack _gamelib/ (your local copy of the game's DLLs) into one archive for moving it to another machine you own.
# The archive is for private transfer only (scp/USB); never commit or publish it.
# usage: tools/pack_gamelib.sh [OUT.tar.gz]      then on the other machine: tar xzf OUT.tar.gz -C STS2-RAI/
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"; cd "$ROOT"
V=$(python3 -c "import json;print(json.load(open('_gamelib/release_info.json'))['version'])")
OUT="${1:-$ROOT/_userdata/gamelib_$V.tar.gz}"
tar czf "$OUT" _gamelib
echo "$OUT ($(du -h "$OUT" | cut -f1)) -> copy it privately, e.g.: scp \"$OUT\" user@server:~/STS2-RAI/ && ssh user@server 'cd ~/STS2-RAI && tar xzf $(basename "$OUT")'"
