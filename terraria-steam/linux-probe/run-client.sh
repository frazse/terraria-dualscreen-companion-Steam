#!/usr/bin/env bash
# Runs inside Steam's Linux compatibility environment.
set -euo pipefail
probe=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
client=$1
shift
cd -- "$(dirname -- "$client")"
export MONO_IOMAP=all
export TERRARIADS_LINUX_PROBE="$probe/TerrariaDSLinuxProbe.dll"
LD_PRELOAD="$probe/libterrariads-mono-probe.so${LD_PRELOAD:+:$LD_PRELOAD}" exec ./Terraria.bin.x86_64 "$@"
