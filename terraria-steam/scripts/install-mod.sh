#!/usr/bin/env bash
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
dest="${1:-${XDG_DATA_HOME:-$HOME/.local/share}/Terraria/tModLoader}"
if [[ ! -d "$dest" ]]; then
    echo "Launch tModLoader once; save directory not found: $dest" >&2
    exit 1
fi
if [[ -f "$here/TerrariaDualScreenSteam.tmod" ]]; then
    mkdir -p "$dest/Mods"
    install -m 644 "$here/TerrariaDualScreenSteam.tmod" "$dest/Mods/"
    echo "Installed mod. Enable Terraria Dual Screen Steam in Workshop > Manage Mods."
else
    src="$here/mod/TerrariaDualScreenSteam"
    [[ -f "$src/build.txt" ]] || { echo "Mod source missing" >&2; exit 1; }
    mkdir -p "$dest/ModSources/TerrariaDualScreenSteam"
    install -m 644 "$src/"*.cs "$src/build.txt" "$src/description.txt" "$dest/ModSources/TerrariaDualScreenSteam/"
    echo "Installed sources. Open Workshop > Develop Mods > Terraria Dual Screen Steam > Build + Reload."
fi
