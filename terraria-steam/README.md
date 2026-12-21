# Terraria Dual Screen Steam — ArmadaOS preview (0.1.0)

Experimental Linux companion for the **Steam tModLoader** edition of Terraria (tML 1.4.4 stable). Inspired by Skifchara's MIT-licensed Android companion; its original sources and instructions are preserved at the repository root. This is a new, read-only PC game bridge and native Qt application, not an APK or a game redistribution.

## Current milestone

- Live inventory and equipment names, counts and selected slot; HP, mana, defense and active buffs.
- Player-centered explored map preview (192×160-tile area sampled every two tiles, 1 Hz), with player position marker.
- Single-player only. No gameplay commands, item movement, crafting, HUD removal, multiplayer integration, textures or item icons yet.
- Telemetry 4 Hz over a random token and UDP loopback only; no external endpoints. The original game is the authority.
- ARM64 native Qt panel; x86-64 build for desktop testing. On ArmadaOS, launch using the secondary Gamescope session via `armada-run-bottom`. Default Qt scale 2, adjustable.

**Not yet tested on hardware.** tModLoader 1.4.4 stable is the initial target. tModLoader uses separate saves from vanilla Terraria; back up worlds/characters, test with a new world and do not assume vanilla and modded Cloud saves sync together.

## Install

1. Install Terraria and [tModLoader](https://store.steampowered.com/app/1281930/tModLoader/) in Steam. Launch tModLoader once, then quit. Ensure the bottom panel is enabled in Armada Control.
2. In [Actions](https://github.com/frazse/terraria-dualscreen-companion-Steam/actions), choose the successful **Steam companion** run; download the ARM64 panel artifact. The zip contains a tar.gz. Extract both on the Thor:

```bash
mkdir -p ~/Games/Terraria-DS-Steam
unzip -o ~/Terraria-DS-Steam-linux-aarch64.zip -d ~/Games/Terraria-DS-Steam
cd ~/Games/Terraria-DS-Steam
tar -xzf Terraria-DS-Steam-linux-aarch64.tar.gz
ldd bin/terrariads-panel | grep 'not found' || true
```

3. If CI produced the separate **Terraria-DS-Steam-mod** artifact, download and extract its `TerrariaDualScreenSteam.tmod` into the same folder (next to launch.sh). Then run:

```bash
./install-mod.sh
```

If no compiled mod artifact is available, this installs the mod source instead. In tModLoader open Workshop → Develop Mods → Terraria Dual Screen Steam → Build + Reload (tML will prompt for SDK setup if needed). If using the Windows build with Proton, pass the exact tModLoader save directory (inside Steam compatdata/1281930) as an argument to install-mod.sh. Native Linux tML uses ~/.local/share/Terraria/tModLoader by default. Some branches use a different save folder; use the actual one.

4. In Workshop → Manage Mods enable **Terraria Dual Screen Steam**, reload if prompted. Set launch options on **tModLoader**, not Terraria:

```text
/var/home/armada/Games/Terraria-DS-Steam/launch.sh %command%
```

**Preserve any existing Armada game wrapper:** prepend the path above to your existing launch options instead of removing that wrapper.

5. Start tModLoader from Steam, enter a new single-player world. The native panel should show live data. The game HUD remains unchanged in this version. Open the Map tab.

## Troubleshooting

```bash
cat ~/.local/state/terrariads-steam/panel.log
find ~/.local/share/Terraria -iname client.log -print
pgrep -af terrariads-panel
```

If the panel is too big, prefix the Steam launch options with `TERRARIADS_SCALE=1.5`; the default is 2. If the panel starts but the game never connects, confirm the mod is enabled, the game is single-player, the wrapper is in tModLoader's launch options and that launch options preserved the original command. If the bottom screen is off, the wrapper launches the game normally.

## Local development

```bash
cmake -S terraria-steam -B build -DCMAKE_BUILD_TYPE=Release
cmake --build build -j2
ctest --test-dir build --output-on-failure
```

Qt6 Core/Widgets/Network and X11 development headers required. To test panel without a game, use two terminals:

```bash
export TERRARIADS_TOKEN=local-test-token-1234
./build/terrariads-panel --port 39612
```

```bash
export TERRARIADS_TOKEN=local-test-token-1234
python3 terraria-steam/scripts/mock.py --port 39612
```

For the mod, build using tModLoader's Develop Mods UI or the tML command-line build. The CI mod build pins a stable tML release. No Terraria assets are shipped or extracted.

## Roadmap

Verify native tML launch on Thor, test live telemetry and map via SDC Benchmark, then add local item icons, map pan/zoom, inventory slot interactions, crafting, chest management and optional HUD hiding. No writes to game state until the read-only milestone is tested.

License: MIT (see repository LICENSE). Unofficial, unaffiliated with Re-Logic or tModLoader.
