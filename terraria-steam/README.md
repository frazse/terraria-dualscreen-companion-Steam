# Terraria Dual Screen Steam — vanilla Proton preview

This experimental Windows game bridge plus native Qt Linux companion targets **vanilla Terraria through Proton**, initially the current 1.4.6-era Windows release. The original Android project is unchanged. The previous tModLoader prototype is preserved in [README-tmodloader.md](README-tmodloader.md), but is not the current build target.

## Features

- 32-bit .NET Framework launcher loads the locally installed Terraria.exe assembly, then calls the game's original entry point. No game files are redistributed or patched on disk.
- Harmony attempts to hook the game's update method. Read-only single-player health, mana, defense, buffs, in-game clock and absolute tile coordinates over token-protected localhost UDP at 4 Hz. Inventory/equipment checked every 750 ms, sent when changed plus a periodic full refresh. Rarity colours, hotbar/coin/ammo labels and equipment categories appear in the panel.
- Interactive explored-map viewer: quick 120×100 preview followed by detail patches up to 480×400 samples (aspect preserved, individual tiles at close zoom); full-world overview, tap to zoom, drag to pan, +/− zoom, Follow recenters only when approaching the viewport edge. The player marker updates independently at 4 Hz. Unexplored tiles stay black; coarse overview can miss narrow passages. Sampling runs only when the Map tab is open and is split across game updates with a ~0.8 ms sampling target per update (not a hard total frame-time guarantee). Detail fills progressively; Follow refreshes nearby patches about every four seconds, with a full repair sweep roughly every 30 seconds. Unchanged refresh patches are not resent except during repair. Follow re-centering reuses recent, exact overlapping detail patches when the sampling grids align. Patches near the player are freshly sampled. Cached data is limited to the preceding viewport and a 15-second lifetime; unaligned views and missing or stale patches are sampled normally. The preview and full periodic repair remain unchanged. Set TERRARIADS_MAP=0 before the launcher to disable it for comparisons. No item movement, multiplayer, crafting, or HUD changes.
- Native ARM64 Qt companion for ArmadaOS and x86_64 for desktop testing. The wrapper retains the rest of Steam's launch command and Proton selection, changing only the game executable argument when enabled.
- **Experimental:** vanilla Terraria 1.4.6.2 launch and read-only inventory/equipment telemetry verified by the user on AYN Thor Max / ArmadaOS under ARM64 Proton-CachyOS 11.0. The original local map feed was verified with the vanilla 1.4.6.2 three-argument color accessor. The interactive whole-world viewer was verified on the Thor at preview resolution; the progressive detail update was verified on the Thor. The lower-overhead refresh and partial inventory packets are pending hardware testing. Update both the launcher and native panel together. Back up characters/worlds first; use a new test character/world. Steam Cloud, achievements, gamepad detection and playtime must be verified; they are not guaranteed. Use Armada FEX Default; Fast failed to launch in user testing.

## Install on desktop Linux (CachyOS) or Thor

Install regular Terraria in Steam and force your preferred Proton version. Run the unmodified game once before testing. Quit the game.

Download the latest successful [Steam companion workflow](https://github.com/frazse/terraria-dualscreen-companion-Steam/actions) artifacts:
- Terraria-DS-Steam-linux-x86_64 for desktop PC, or Terraria-DS-Steam-linux-aarch64 for AYN Thor.
- Terraria-DS-Steam-vanilla (same for both devices).

Example for desktop:
```bash
mkdir -p ~/Games/Terraria-DS-Steam
unzip -o ~/Downloads/Terraria-DS-Steam-linux-x86_64.zip -d ~/Games/Terraria-DS-Steam
cd ~/Games/Terraria-DS-Steam
tar -xzf Terraria-DS-Steam-linux-x86_64.tar.gz
mkdir -p vanilla
unzip -o ~/Downloads/Terraria-DS-Steam-vanilla.zip -d vanilla
bash ./install-vanilla.sh
```

On Thor, use aarch64 instead of x86_64 and copy the ZIPs via SSH. The installer accepts a custom game path as its first argument. It installs new launcher files alongside Terraria.exe, which remains untouched. Stop if another Harmony installation is detected.

Set the Steam launch options for **Terraria** (AppID 105600), not tModLoader:

Desktop (replace the home path as needed):
```text
TERRARIADS_VANILLA=1 TERRARIADS_DESKTOP=1 /home/azu/Games/Terraria-DS-Steam/launch.sh %command%
```

Thor (enable secondary display in Armada Control):
```text
TERRARIADS_VANILLA=1 /var/home/armada/Games/Terraria-DS-Steam/launch.sh /usr/libexec/armada/armada-game-launch %command%
```

Preserve your existing Armada game wrapper within the command. Do not remove it. Enter a new single-player world. On desktop the companion appears as a separate window; on Thor it should appear on the secondary screen. Use TERRARIADS_SCALE=1 on desktop if the default scale of 2 is too large.

## Diagnostics

```bash
cat "$HOME/.local/share/Steam/steamapps/common/Terraria/TerrariaDS.log"
cat ~/.local/state/terrariads-steam/launcher.log
cat ~/.local/state/terrariads-steam/panel.log
```

Optional: set `TERRARIADS_PROFILE=1` before the launch wrapper to log average state extraction and map sampling timings plus sampled/reused patch counts every 15 seconds. Disable profiling for normal use.

Expected sequence: launcher reports CLR/bitness, game assembly, entry point, installed update hook and first state packet. In a world, the map should log the first explored map sent with preview/detail dimensions. If the launcher or hook fails, send both logs. Remove the added Steam launch options to return to the original game immediately; the extra files are not used in normal launch. Do not remove shared dependencies used by other mods.

## Development

Qt6 Core/Widgets/Network and X11 development headers are required for the native panel.
```bash
cmake -S terraria-steam -B build -DCMAKE_BUILD_TYPE=Release
cmake --build build -j2
ctest --test-dir build --output-on-failure
dotnet build terraria-steam/vanilla/TerrariaDSLauncher.csproj -c Release
```

Roadmap: benchmark the bounded overlapping map cache on ARM64 Proton; add locally sourced item icons and refine map navigation, later touchscreen inventory, crafting and optional HUD hiding. No writes to game state until the read-only milestone is tested.

MIT license; Harmony is an external MIT-licensed dependency. Unofficial, unaffiliated with Re-Logic.
