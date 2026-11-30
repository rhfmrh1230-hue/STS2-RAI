#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../../.."
dotnet_bin="${DOTNET_BIN:-$HOME/.dotnet/dotnet}"
sdk_dir="$(dirname "$dotnet_bin")/sdk/$("$dotnet_bin" --version)"
framework='/mnt/c/Windows/Microsoft.NET/Framework64/v4.0.30319'
refs=()
for assembly in mscorlib System System.Core System.Drawing System.Windows.Forms System.Net.Http System.Web.Extensions; do
  refs+=("-reference:$framework/$assembly.dll")
done
mkdir -p _userdata/overlay
"$dotnet_bin" "$sdk_dir/Roslyn/bincore/csc.dll" -nologo -noconfig -nostdlib -nowarn:0649 -target:winexe -optimize+ "${refs[@]}" -out:_userdata/overlay/RaiOverlay.exe tools/live/overlay/Overlay.cs tools/live/overlay/Panel.cs
