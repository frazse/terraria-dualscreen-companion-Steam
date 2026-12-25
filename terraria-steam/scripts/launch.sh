#!/usr/bin/env bash
set -u
logdir="${XDG_STATE_HOME:-$HOME/.local/state}/terrariads-steam"
wrapper_log=/dev/null
if mkdir -p "$logdir"; then wrapper_log="$logdir/launcher.log"; fi
note() { printf '%s\n' "$*" >>"$wrapper_log"; printf '%s\n' "$*" >&2; }
{
    printf '\n=== %s ===\n' "$(date -Is)"
    printf 'cwd=%q vanilla=%q desktop=%q runtime=%q\n' "$PWD" "${TERRARIADS_VANILLA:-0}" "${TERRARIADS_DESKTOP:-0}" "${XDG_RUNTIME_DIR:-}"
    printf 'argv:'; printf ' %q' "$@"; printf '\n'
} >>"$wrapper_log"
if (( $# == 0 )); then echo "Usage: $0 <Steam command> [args...]" >&2; exit 2; fi
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
panel="$here/bin/terrariads-panel"
if [[ ! -x "$panel" ]]; then note "Terraria DS Steam panel missing; starting game normally."; exec "$@"; fi
if [[ "${TERRARIADS_DESKTOP:-0}" == 1 ]]; then
    bottom=()
elif command -v armada-run-bottom >/dev/null && [[ -r "${XDG_RUNTIME_DIR:-/run/user/$UID}/armada-bottom-env" ]]; then
    bottom=(armada-run-bottom --defaults --)
else
    note "Armada bottom screen inactive; starting game normally."
    exec "$@"
fi
mac_executable() {
    python3 -I - "$1/Contents/Info.plist" "$2" <<'PY' || note "Could not set the bundle executable to $2"
import plistlib, sys
path, name = sys.argv[1], sys.argv[2]
with open(path, "rb") as f:
    info = plistlib.load(f)
if info.get("CFBundleExecutable") != name:
    info["CFBundleExecutable"] = name
    with open(path + ".new", "wb") as f:
        plistlib.dump(info, f)
    import os
    os.replace(path + ".new", path)
PY
}
linux_probe=
mac_bridge=
panel_dir=$PWD
# macOS build through Machlator: Steam passes Terraria.app (or its MacOS/Terraria script). MonoKickstart runs
# <name>.exe for <name>.bin.osx, so a copy of the game's runtime named TerrariaDS.bin.osx starts the bridge,
# which then runs Terraria.exe. Steam updates and file checks remove the copies, so they are refreshed each start.
argv=("$@")
for i in "${!argv[@]}"; do
    argument="${argv[$i]}"
    case "$argument" in
        *Terraria.app|*Terraria.app/*) ;;
        *) continue ;;
    esac
    app="${argument%%Terraria.app*}Terraria.app"
    macos="$app/Contents/MacOS" resources="$app/Contents/Resources"
    panel_dir=$resources
    # The bundle's executable is MonoKickstart's shell script, which Machlator cannot run, and Machlator starts
    # whatever Info.plist names. Point it at the runtime itself (or at the bridge's copy, below).
    mac_executable "$app" Terraria.bin.osx
    # MonoKickstart's script also put MacOS/osx on the library path; the runtime looks beside the game's .exe.
    export DYLD_LIBRARY_PATH="$macos/osx${DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}"
    for lib in "$macos"/osx/*.dylib; do
        [[ -e "$resources/${lib##*/}" ]] || ln -s "../MacOS/osx/${lib##*/}" "$resources/${lib##*/}" || :
    done
    if [[ "${TERRARIADS_MAC:-1}" != 1 ]]; then break; fi
    if [[ ! -f "$here/mac-bridge/TerrariaDS.exe" || ! -f "$macos/Terraria.bin.osx" ]]; then
        note "Mac bridge or game runtime missing; starting the game without telemetry."
        break
    fi
    if cmp -s "$macos/Terraria.bin.osx" "$macos/TerrariaDS.bin.osx" ||
        { cp -f "$macos/Terraria.bin.osx" "$macos/TerrariaDS.bin.osx.new" && mv -f "$macos/TerrariaDS.bin.osx.new" "$macos/TerrariaDS.bin.osx"; }; then
        if cp -f "$here/mac-bridge/TerrariaDS.exe" "$here/mac-bridge/TerrariaDS.exe.config" "$here/mac-bridge/Newtonsoft.Json.dll" "$resources/"; then
            mac_bridge="$macos/TerrariaDS.bin.osx"
            mac_executable "$app" TerrariaDS.bin.osx
            note "Using Mac telemetry bridge: $mac_bridge"
        fi
    fi
    [[ -n "$mac_bridge" ]] || note "Mac bridge could not be installed; starting the game without telemetry."
    break
done
if [[ -n "$mac_bridge" ]]; then
    :
elif [[ "${TERRARIADS_LINUX:-0}" == 1 ]]; then
    argv=("$@")
    for i in "${!argv[@]}"; do
        argument="${argv[$i]}"
        if [[ "${argument##*/}" == Terraria && -x "$argument" && -f "${argument}.bin.x86_64" ]]; then
            linux_probe="$here/linux-probe"
            argv=("${argv[@]:0:i}" "$linux_probe/run-client.sh" "$argument" "${argv[@]:i+1}")
            break
        fi
    done
    if [[ -z "$linux_probe" || ! -x "$linux_probe/run-client.sh" || ! -r "$linux_probe/libterrariads-mono-probe.so" ||
          ! -r "$linux_probe/TerrariaDSLinuxProbe.dll" || ! -r "$linux_probe/Newtonsoft.Json.dll" ]]; then
        note "Linux Terraria client or probe files missing; starting game normally."
        exec "$@"
    fi
    set -- "${argv[@]}"
    note "Using experimental Linux telemetry bridge"
elif [[ "${TERRARIADS_VANILLA:-0}" == 1 ]]; then
    argv=("$@")
    found=0
    for i in "${!argv[@]}"; do
        base="${argv[$i]##*/}"
        if [[ "${base,,}" == terraria.exe && -f "${argv[$i]}" ]]; then
            launcher="$(dirname -- "${argv[$i]}")/TerrariaDSLauncher.exe"
            if [[ ! -f "$launcher" || ! -f "${launcher%/*}/0Harmony.dll" ]]; then
                note "Vanilla bridge missing: $launcher; launching original Terraria."
                exec "$@"
            fi
            note "Using vanilla bridge: $launcher"
            argv[$i]="$launcher"
            found=1
            break
        fi
    done
    if (( ! found )); then note "Terraria.exe argument not found; starting game normally."; exec "$@"; fi
    set -- "${argv[@]}"
fi
# Touch controls and HUD hiding are the normal setup; set any of these to 0 in the launch options to turn it off.
export TERRARIADS_HOTBAR="${TERRARIADS_HOTBAR:-1}" TERRARIADS_INVENTORY="${TERRARIADS_INVENTORY:-1}"
export TERRARIADS_HIDE_HUD="${TERRARIADS_HIDE_HUD:-1}"
for name in $(compgen -e); do
    case $name in
        TERRARIA_*|TERRARIADS_*) [[ $name =~ ^TERRARIADS_(HOTBAR|INVENTORY|HIDE_HUD|PORT|TOKEN|MAC|MAC_LOG|LINUX|LINUX_LOG|LINUX_PROBE|VANILLA|DESKTOP|SCALE|PROFILE|MAP|BOTTOM_PLATFORM|BACKGROUND|FLASHES|UI_SOUNDS)$ ]] ||
            note "Unknown launch option $name (typo?)" ;;
    esac
done
export TERRARIADS_PORT="$(( 20000 + RANDOM % 35000 ))"
if ! read -r TERRARIADS_TOKEN </proc/sys/kernel/random/uuid; then note "Session token unavailable"; exec "$@"; fi
export TERRARIADS_TOKEN
flags=()
platform=()
if (( ${#bottom[@]} )); then
    flags=(--fullscreen)
    # XWayland allows the panel to claim Gamescope's bottom layer.
    # An explicit wayland override is useful for diagnostic testing.
    platform=("QT_QPA_PLATFORM=${TERRARIADS_BOTTOM_PLATFORM:-xcb}")
    if [[ "${TERRARIADS_BOTTOM_PLATFORM:-xcb}" == xcb ]]; then flags+=(--claim-bottom); fi
elif [[ -n "${DISPLAY:-}" ]]; then
    # XWayland supports WM_HINTS input=false for a clickable companion window.
    platform=("QT_QPA_PLATFORM=xcb")
    flags=(--no-focus)
fi
logdir="${XDG_STATE_HOME:-$HOME/.local/state}/terrariads-steam"
if mkdir -p "$logdir"; then
    log="$logdir/panel.log"
else
    log=/dev/null
fi
note "Starting companion panel on port $TERRARIADS_PORT"
# Use host Qt and avoid inherited Steam/Proton library injection for the native panel.
# The panel reads item art from Content/Images under its working directory.
(cd -- "$panel_dir" && exec env -u LD_PRELOAD -u LD_LIBRARY_PATH "${bottom[@]}" env -u LD_PRELOAD -u LD_LIBRARY_PATH -u QT_QPA_PLATFORM "${platform[@]}" "QT_SCALE_FACTOR=${TERRARIADS_SCALE:-2}" "$panel" --port "$TERRARIADS_PORT" "${flags[@]}") >"$log" 2>&1 &
panel_pid=$!
game_pid=
cleanup() { kill "$panel_pid" 2>/dev/null || :; wait "$panel_pid" 2>/dev/null || :; }
stop() { if [[ -n "$game_pid" ]]; then kill -TERM "$game_pid" 2>/dev/null || :; fi; }
trap cleanup EXIT
trap stop TERM INT
if [[ -n "$mac_bridge" ]]; then
    TERRARIADS_MAC_LOG="$logdir/mac-bridge.log" "$@" &
elif [[ -n "$linux_probe" ]]; then
    TERRARIADS_LINUX_LOG="$logdir/linux-probe.log" "$@" &
else
    "$@" &
fi
game_pid=$!
wait "$game_pid"; result=$?
# A trapped signal can interrupt wait before the child has exited.
if kill -0 "$game_pid" 2>/dev/null; then wait "$game_pid"; result=$?; fi
note "Game exited with status $result"
exit "$result"
