#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
game="${1:-$HOME/.local/share/Steam/steamapps/common/Terraria}"
source="${2:-$here/vanilla}"
[[ -f "$game/Terraria.exe" ]] || { echo "Terraria.exe missing: $game" >&2; exit 1; }
for f in TerrariaDSLauncher.exe 0Harmony.dll; do
    [[ -f "$source/$f" ]] || { echo "Missing bridge artifact: $source/$f" >&2; exit 1; }
done
# Never overwrite another mod loader's Harmony dependency.
if [[ -f "$game/0Harmony.dll" && ! -f "$game/TerrariaDSLauncher.exe" ]] &&
    ! cmp -s "$game/0Harmony.dll" "$source/0Harmony.dll"; then
    echo "Existing unrelated 0Harmony.dll; use a clean vanilla install." >&2; exit 1
fi
install -m 644 "$source/TerrariaDSLauncher.exe" "$game/"
install -m 644 "$source/0Harmony.dll" "$game/"
if [[ -f "$source/TerrariaDSLauncher.exe.config" ]]; then
    install -m 644 "$source/TerrariaDSLauncher.exe.config" "$game/"
fi
echo "Installed vanilla bridge; original Terraria.exe unchanged."
