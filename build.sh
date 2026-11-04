#!/usr/bin/env bash
# Builds GPU-P VM Manager on macOS or Linux: compiles every project and publishes the self-contained Windows app.
# The MSI needs Windows (WiX runs only there): run build.ps1 on Windows for it.
#
#   ./build.sh [Debug|Release]
set -euo pipefail
cd "$(dirname "$0")"
CONFIG="${1:-Release}"
DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

"$DOTNET" build GpuPvmManager.sln -c "$CONFIG" -p:Platform=x64
rm -rf artifacts/publish
"$DOTNET" publish src/GpuPvmManager.App -c "$CONFIG" -r win-x64 -o artifacts/publish
echo "App: artifacts/publish/GpuPvmManager.exe (MSI: run build.ps1 on Windows)"
