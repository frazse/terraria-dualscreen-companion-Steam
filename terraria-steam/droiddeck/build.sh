#!/usr/bin/env bash
# Builds dist/terrariads-steam.ddcompanion for DroidDeck. Needs the .NET SDK; no game files go in.
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
dotnet="$(command -v dotnet || echo "$HOME/.dotnet/dotnet")"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
mkdir -p "$stage/game" "$here/dist"
"$dotnet" build -c Release -v quiet -nologo "$here/launcher" -o "$stage/build"
cp "$stage/build/TerrariaDSDroidDeck.exe" "$stage/game/"
cp -r "$here/companion.json" "$here/page" "$here/../../LICENSE" "$stage/"
rm -rf "$stage/build"
out="$here/dist/terrariads-steam.ddcompanion"
rm -f "$out"
python3 - "$stage" "$out" <<'PY'
import sys, zipfile
from pathlib import Path
root = Path(sys.argv[1])
with zipfile.ZipFile(sys.argv[2], "w", zipfile.ZIP_DEFLATED) as z:
    for f in sorted(p for p in root.rglob("*") if p.is_file()):
        info = zipfile.ZipInfo(f.relative_to(root).as_posix(), (2026, 1, 1, 0, 0, 0))
        info.external_attr, info.compress_type = 0o644 << 16, zipfile.ZIP_DEFLATED
        z.writestr(info, f.read_bytes())
PY
echo "$out"
