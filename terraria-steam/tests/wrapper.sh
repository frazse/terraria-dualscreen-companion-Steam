#!/usr/bin/env bash
set -euo pipefail
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin"
cp "$(dirname "$0")/../scripts/launch.sh" "$tmp/launch.sh"
chmod +x "$tmp/launch.sh"
cat > "$tmp/bin/terrariads-panel" <<'PANEL'
#!/usr/bin/env bash
trap 'exit 0' TERM
while :; do sleep 0.1; done
PANEL
chmod +x "$tmp/bin/terrariads-panel"
# Desktop override avoids dependence on Armada hardware.
XDG_RUNTIME_DIR="$tmp" TERRARIADS_DESKTOP=1 XDG_STATE_HOME="$tmp/state" "$tmp/launch.sh" bash -c 'test -n "$TERRARIADS_TOKEN" && test "$TERRARIADS_PORT" -gt 1024'
rc=0
XDG_RUNTIME_DIR="$tmp" TERRARIADS_DESKTOP=1 XDG_STATE_HOME="$tmp/state" "$tmp/launch.sh" bash -c 'exit 7' || rc=$?
test "$rc" = 7
rm "$tmp/bin/terrariads-panel"
"$tmp/launch.sh" bash -c 'exit 0'
echo 'Wrapper tests passed'
# The exact executable argument is replaced without altering Proton or other arguments.
mkdir -p "$tmp/game dir"
touch "$tmp/game dir/Terraria.exe" "$tmp/game dir/TerrariaDSLauncher.exe" "$tmp/game dir/0Harmony.dll"
cp /bin/true "$tmp/bin/terrariads-panel"
TERRARIADS_VANILLA=1 TERRARIADS_DESKTOP=1 XDG_RUNTIME_DIR="$tmp" XDG_STATE_HOME="$tmp/state" \
    "$tmp/launch.sh" bash -c 'test "$1" = "$2/TerrariaDSLauncher.exe"' check "$tmp/game dir/Terraria.exe" "$tmp/game dir"
