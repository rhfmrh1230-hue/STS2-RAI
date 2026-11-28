#!/usr/bin/env bash
# Download your own copy of Slay the Spire 2 (Steam app 2868840, Windows build: the managed DLLs are OS-independent)
# with SteamCMD on any Linux box, then copy the DLLs the simulator needs into _gamelib/.
# Needs a Steam account that owns the game (Steam Guard code is asked interactively the first time).
# usage: tools/fetch_gamelib_steamcmd.sh STEAM_USERNAME [INSTALL_DIR]
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
USER_NAME="${1:?steam username}"; DIR="$(realpath -m "${2:-$HOME/sts2_game}")"
if ! command -v steamcmd >/dev/null; then
  mkdir -p "$HOME/steamcmd" && cd "$HOME/steamcmd"
  [ -x steamcmd.sh ] || curl -sqL https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz | tar zxf -
  STEAMCMD="$HOME/steamcmd/steamcmd.sh"
else STEAMCMD=steamcmd; fi
"$STEAMCMD" +@sSteamCmdForcePlatformType windows +force_install_dir "$DIR" +login "$USER_NAME" +app_update 2868840 validate +quit
mkdir -p "$ROOT/_gamelib"
cp "$DIR"/data_sts2_windows_x86_64/*.dll "$DIR"/release_info.json "$ROOT/_gamelib/"
echo "_gamelib ready: $(python3 -c "import json;print(json.load(open('$ROOT/_gamelib/release_info.json'))['version'])" 2>/dev/null)"
