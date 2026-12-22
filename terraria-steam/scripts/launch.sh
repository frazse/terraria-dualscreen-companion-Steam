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
linux_probe=
if [[ "${TERRARIADS_LINUX:-0}" == 1 ]]; then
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
env -u LD_PRELOAD -u LD_LIBRARY_PATH "${bottom[@]}" env -u LD_PRELOAD -u LD_LIBRARY_PATH -u QT_QPA_PLATFORM "${platform[@]}" "QT_SCALE_FACTOR=${TERRARIADS_SCALE:-2}" "$panel" --port "$TERRARIADS_PORT" "${flags[@]}" >"$log" 2>&1 &
panel_pid=$!
game_pid=
cleanup() { kill "$panel_pid" 2>/dev/null || :; wait "$panel_pid" 2>/dev/null || :; }
stop() { if [[ -n "$game_pid" ]]; then kill -TERM "$game_pid" 2>/dev/null || :; fi; }
trap cleanup EXIT
trap stop TERM INT
if [[ -n "$linux_probe" ]]; then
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
