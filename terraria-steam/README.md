# Terraria Dual Screen Steam — vanilla Proton preview

This experimental Windows game bridge plus native Qt Linux companion targets **vanilla Terraria through Proton**, initially the current 1.4.6-era Windows release. The original Android project is unchanged. The previous tModLoader prototype is preserved in [README-tmodloader.md](README-tmodloader.md), but is not the current build target.

## Features

- 32-bit .NET Framework launcher loads the locally installed Terraria.exe assembly, then calls the game's original entry point. No game files are redistributed or patched on disk.
- Harmony attempts to hook the game's update method. Read-only single-player health, mana, defense, buffs, in-game clock and absolute tile coordinates over token-protected localhost UDP at 4 Hz. Inventory/equipment checked every 750 ms, sent when changed plus a periodic full refresh. The touch inventory grid shows the hotbar, backpack, coin and ammo slots, with stack counts, rarity colours, favourites and the selected hotbar slot. The Equipment tab shows armour, accessories, vanity and dyes in separate rows. Tap a slot to inspect its name and stack, then tap **Details** for the game’s item description and intrinsic stats, including damage, defense and tool power where available. Tap a buff icon to see its name. The bridge reads detailed item data only when requested.
- Item and buff icons are read on demand by the native panel from the locally installed game’s `Content/Images` XNB files. The panel caches decoded icons in memory and shows names when a texture is unavailable. The build does not distribute game art.
- Interactive explored-map viewer: quick preview of about 12,000 cells followed by detail patches at four times the resolution, shaped like the panel's map box so Follow and zoomed views fill it (up to 512×512 samples, individual tiles at close zoom); full-world overview, tap to zoom, drag to pan, pinch to zoom, +/− zoom, Follow recenters only when approaching the viewport edge. The player marker updates independently at 4 Hz. Unexplored tiles stay black; coarse overview can miss narrow passages. Sampling runs only when the Map tab is open and is split across game updates with a ~0.8 ms sampling target per update (not a hard total frame-time guarantee). Detail fills progressively; Follow refreshes nearby patches about every four seconds, with a full repair sweep roughly every 30 seconds. Unchanged refresh patches are not resent except during repair. When both components support it, detail patches use packed RGB over the existing authenticated localhost session, skipping JSON and Base64 processing for pixel data. The bridge keeps the JSON patch format for older panels. Follow re-centering reuses recent, exact overlapping detail patches when the sampling grids align. Patches near the player are freshly sampled. Cached data is limited to the preceding viewport and a 15-second lifetime; unaligned views and missing or stale patches are sampled normally. The preview and full periodic repair remain unchanged. Set TERRARIADS_MAP=0 before the launcher to disable it for comparisons. Optional HUD hiding is described below.
- Native ARM64 Qt companion for ArmadaOS and x86_64 for desktop testing. The wrapper retains the rest of Steam's launch command and Proton selection, changing only the game executable argument when enabled.
- **Experimental:** vanilla Terraria 1.4.6.2 launch and read-only inventory/equipment telemetry verified by the user on AYN Thor Max / ArmadaOS under ARM64 Proton-CachyOS 11.0. The original local map feed was verified with the vanilla 1.4.6.2 three-argument color accessor. The interactive whole-world viewer was verified on the Thor at preview resolution; the progressive detail update was verified on the Thor. A Thor benchmark confirmed overlap reuse in Follow mode. The latest bridge compares slot snapshots directly and shares tile coordinates between state and map telemetry. A Thor test confirmed the inventory and equipment grids render local item icons, rarity borders and stack counts, and that tapping a slot displays its details. A subsequent Follow benchmark measured 0.31 ms per map update with packed patches versus 0.72 ms on the previous build. Average FPS rose from 31.65 to 33.45 in those two captures. Favourite indicators, buff icons, pinch zoom and the new Details screen still need hardware verification. Update both the launcher and native panel together. Back up characters/worlds first; use a new test character/world. Steam Cloud, achievements, gamepad detection and playtime must be verified; they are not guaranteed. Use Armada FEX Default; Fast failed to launch in user testing.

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

## Optional touchscreen hotbar selection

Add `TERRARIADS_HOTBAR=1` before the launch wrapper to enable hotbar selection in a single-player world. Tap a hotbar slot in Inventory, then tap **Hold item**. The bridge calls Terraria’s own selection routine when its selection state permits a change. The panel highlights the slot reported by the game. Tap **Details** to inspect an occupied slot.

## Optional touchscreen inventory moves

Add `TERRARIADS_INVENTORY=1` before the launch wrapper to rearrange the inventory in a single-player world. It can be combined with `TERRARIADS_HOTBAR=1`. Tap an item in Inventory, tap **Move**, then tap the destination slot. Tap the item again or **Cancel** to abort. Two different items swap places. Two stacks of the same item combine up to the game's maximum stack, and any remainder stays in the original slot. The coin column accepts only coins and the ammo column only items the game's ammo-slot rule allows. The bridge refuses a move while an item is in use or the mouse cursor holds an item. It also refuses the move if either slot changed since the panel last updated. The cursor slot is never moved. Moves were verified in a live single-player world on the CachyOS Linux client. Proton and Thor verification is pending. The launcher log records whether inventory control was enabled. Terraria 1.4.6.2 has no separate recipe refresh routine, so the log reports that none was found. This option changes your character's inventory, so use a test character first.

### Filter chips and Stack to chests

Chips above the inventory, **All**, **Weapons**, **Tools**, **Armour**, **Potions** and **Blocks**, dim the backpack items of other kinds, as in the Android companion. The hotbar, coins and ammo are never dimmed. While no item is selected and no chest is open, **Stack to chests** runs the game's quick stack to nearby chests, the same as its button next to the inventory. It respects the game's smart-stack setting.

### Drag and drop

With the same option, you can also drag items instead of tapping **Move**. Press an item and drag it onto another inventory slot, including the trash slot, to move or swap it. The same rules as **Move** apply. You can also drop an item on a tab's label. Inventory → **Equipment** equips it, Inventory → **Chest** stores it in the open chest, and Inventory → **Nearby** sells it while a shop is open. Equipment or Chest → **Inventory** unequips or takes the item. A caption above your finger says what letting go will do, and the target slot or tab is highlighted. Letting go anywhere else does nothing. Each drop uses the same game routine as the matching button.

Edge gestures work like upstream's. While dragging an inventory item, hold it against an edge of the panel until the edge glows (about a third of a second), then let go:
- **Top edge:** drops the item into the world.
- **Bottom edge:** uses it, the same as the item window's Use, Drink or Open, or equips it.
- **Right edge:** moves it to the trash slot. This swaps with the trash can's item, so it can be recovered.
- **Left edge:** toggles favourite.

Favourites cannot be dropped or trashed this way. Passing over an edge without holding does nothing. **Double-tap** a stack to split half of it into the first free slot.

### Equip and unequip

With the same option, Inventory shows **Equip** for items the game can equip: armour, accessories, dyes, hooks, mounts and pets. It calls the game's own right-click equip routine, which chooses the slot, swaps out the current piece and refuses duplicate accessories or locked accessory slots. Hooks, mounts and pets go to the game's misc equipment slots, which the panel does not show yet. In Equipment, tap an item and **Unequip** to return it to the inventory, as the game's shift-click does. A full inventory refuses the transfer. Equipping and unequipping an accessory were verified on the CachyOS Linux client. Armour, dyes and Thor still need verification. The launcher log records whether equipment control was enabled.

### Trash

With the same option, the empty cell under the ammo column shows the game's trash can. **Trash** behaves like the game's quick trash. It moves the item into the trash can and permanently replaces whatever was there before. If the trash can is occupied, the button changes to **Replace trash** and needs a second tap within three seconds. Favorited items cannot be trashed. To restore an item, tap the trash slot, tap **Move** and pick an inventory slot. Moving an item onto the trash slot swaps it with the trash can's item, so nothing is lost. Journey mode research is not triggered by trashing from the panel. Trashing, replacing and restoring were verified on the CachyOS Linux client.

### Chests and personal storage

With the same option, opening a chest, Piggy Bank, Safe, Defender's Forge or Void Vault in the game shows a **Chest** tab on the panel and switches to it. The tab hides again when the container closes. **Loot all**, **Deposit all**, **Quick stack** and **Restock** call the game's own container buttons. Tap a container item and **Take** to move it to the inventory, as the game's shift-click does. While a container is open, Inventory shows **Store** in place of **Trash**. It places the item the way the game's shift-click does, filling existing stacks first. Favorited items stay where they are. Very large containers are shown without scrolling, so slots become small. Chest transfers and container buttons were verified on the CachyOS Linux client.

### Crafting

With the same option, a **Craft** tab lists the recipes you can make now and how many times. It uses the game's own recipe checks for materials, nearby crafting stations, liquids and biomes. It includes the open container, and nearby chests when the game's craft-from-nearby-chests setting is on. Select a recipe and tap **Craft 1**, **Craft 10** or **Craft all**. The bridge calls the game's crafting routine in quick-craft mode, so results go straight to the inventory. If the inventory has no room, the remainder stays on the cursor and the status line says so. The list is scanned only while the Craft tab is open, refreshes every two seconds and shows at most 400 recipes. **Details** shows the selected recipe's ingredients with the amounts you own, including recipe groups such as "Any Wood". It also shows the required crafting stations and the result's description. **Keys** opens an on-screen keypad for **Search recipes**. Filtering happens on the panel, and the panel never takes keyboard focus from the game. Crafting, recipe Details and keypad search were verified on the CachyOS Linux client.

### Accessory visibility, pets, loadouts and buffs

With the same option, selecting an accessory on the Equipment tab shows **Hide** / **Show**, the game's visibility tick for that slot. Hidden accessories are marked on the grid. As on PC, armour slots have no visibility tick, and wings are covered because they are accessories. When a pet or light pet is equipped, **Pet** and **Light** buttons above the grid run the game's pet and light toggles. **Loadout 1–3** switch equipment loadouts through the game's loadout routine; the current one is highlighted, and the game refuses a switch while an item is in use. Tap a buff, then **End buff** to remove it with the game's buff right-click routine. Debuffs cannot be ended, as in the game. Hide / Show, the pet and light toggles and loadout switching were verified on the CachyOS Linux client. **End buff** still needs a live check.

### Recipe lookup, banners and repeat crafting

With the same option, the details page of any item or recipe has a **Recipes** button. It lists the recipes that make the item and the recipes that use it, with item icons, ingredients and crafting stations, like the Guide's lookup. Tap a listed item to look up its own recipes. It matches ingredients with the game's own test, so recipe groups such as "Any Wood" count. Up to 40 and 60 entries are listed. **Banners** on the Craft tab lists the kill banners you have earned and not yet claimed. **Claim 1** and **Claim all** use the game's claim request. As if the inventory were closed, claimed banners go straight to the player rather than onto the cursor. Holding **Craft 1** repeats it, like holding the game's craft button. The recipe lookup was verified on the CachyOS Linux client, and its links and hold-to-repeat on the Thor's Linux client. Banner claiming still needs a live check. **Look up** beside the Craft search box searches every item that any recipe makes or uses, not just what you can craft now. Each match opens the same lookup. Talking to the Guide adds a **Recipe lookup** button to the conversation, which opens the Craft tab with the keypad ready, like the Guide's own crafting window.

### People, nearby NPCs and shops

With the same option, a **People** tab lists the world's town NPCs with their head icons. It shows whether each one is homeless, travels without a house, or where their home is from where you stand. Stand inside a room and tap **Check room here** to run the game's own housing check. The room is outlined on the game screen as usual, and the panel shows what the game says, such as a missing light source. Select an NPC and tap **Move in here** to assign them that room, or **Move out** to make them homeless. Both use the game's housing menu routines.

When a town NPC is close enough to talk to, as the game's right-click allows, a **Nearby** tab appears. Select the NPC and tap **Talk** to start the conversation, as a right-click does. A conversation started in the game also brings the tab forward. The tab shows what the NPC says and the conversation's own buttons, read from the game's list: Shop, Happiness, Heal with its price, Quest, Close and the rest. Buttons that need the game's own window, such as the Tinkerer's reforge or the Guide's crafting slot, open that window on the game screen.

While a shop is open, the tab lists its stock with prices and your savings across the inventory and banks. **Buy 1** pays the game's price and puts the item straight into the inventory rather than onto the cursor; holding it repeats. **Details** shows the picked item's stats and tooltip. Inventory's **Trash** button becomes **Sell**, the game's shift-click sale, which also lets you buy the item back from the shop. Favourites and coins cannot be sold. On the Thor's Linux client, the People list, room check, move-in and move-out, and talking to nearby NPCs were verified. Conversation buttons, shops, buying and selling still need a live check.

### Sort, favourite, split, drop and use

With the same option, **Sort** appears under the inventory grid while no item is selected. It runs the game's own inventory sort, which leaves the hotbar, coins, ammo and favourites in place. The Chest tab gets a **Sort** button that runs the game's container sort. The item **Details** page for an inventory slot has an action row:

The page lists reforge changes such as +10% damage or −5% speed in green when better and red when worse. These come from the game's own tooltip builder, so they match the game's tooltip.

- **Favourite** / **Unfavourite** toggles the game's favourite mark.
- **Split** moves half the stack into the first empty backpack slot, or the hotbar if the backpack is full.
- **Drop** throws the item into the world like the game's throw key. It needs a second tap within three seconds, and favourites cannot be dropped.
- **Drink** appears for healing and mana potions. It runs the game's quick heal or quick mana, but only when the game would pick this exact potion; otherwise the status line says a different potion would be used first. Potion sickness, full life and full mana are reported.
- **Use** appears for buff potions and runs the game's quick-buff check and buff routine for that item.
- **Use** also appears for permanent upgrades: Life Crystal, Mana Crystal, Life Fruit, Demon Heart, Torch God's Favor, Artisan Loaf, the Advanced Combat Techniques books, Peddler's Satchel and the shimmer upgrades (Aegis Crystal and the rest). It runs the game's own routine for that item and consumes one only when the game applies it. An upgrade at its limit, or one not yet allowed (Life Fruit before 400 life, Demon Heart outside Expert mode), is refused.
- **Open** appears for bags, crates, herb bags, presents and lock boxes and runs the game's right-click open routine. A lock box without its key stays closed. Opening herb bags was verified on the CachyOS Linux client.

Boss summons and other items that need the game's use animation are not usable from the panel. Sort, favourite, split, drop and use were verified on the CachyOS Linux client.

## Info accessories, hearts and pause

These need no launch option. When info accessories are active (watch, weather radio, sextant, fish finder, metal detector, lifeform analyzer, radar, tally counter, DPS meter, stopwatch, compass and depth meter), their readings appear as a row of chips under the buffs, with the game's own icons and text. Tap any chip to list them all. A reading the game's info bar is set to hide stays hidden, except while the inventory is open, as in the game. The readings use the same game fields and text as the info bar, recalculated by the bridge; the stopwatch shows the game's own rolling average, and the radar and lifeform analyzer show the game's last scan.

Tap the health or mana bar to switch to the game's classic hearts and stars, including golden hearts above 400 life; tap the hearts to go back. The choice is remembered.

**Pause** opens the game's in-game settings window, which pauses single-player like the Esc menu. It closes any open chest or NPC dialog, as the game does. **Resume** closes it again and restores the inventory to how it was. If the panel stops responding for five seconds, the bridge closes the window it opened. Info readings, hearts and stars, and pause were verified on the CachyOS Linux client.

## Chat and emotes

A **Chat** tab shows the game's recent chat lines with the game's colours, and item links appear as the item's name. The panel never takes keyboard focus from the game, so it has its own keyboard. Type a message and tap **Send**, which does what Enter does in the game's chat box in single-player. Commands such as `/roll`, `/emote` and `/playing` work; the game's debug commands are not run. **Emotes** shows the game's emote menu, grouped as in the game and including only the emotes the world has unlocked, such as bosses defeated. Tap one to show its bubble over your character. Chat and emotes need no launch option. The chat log, sending and emotes were verified on the Thor's Linux client.

## Bestiary

**Bestiary** on the People tab shows the game's bestiary as a grid of portraits in the game's order. Creatures you have not found yet appear as silhouettes. Filters pick enemies, bosses, critters, town NPCs or what you have found, and the line underneath counts your progress. Tap an entry for its details. Each part unlocks by the same rules as the game's bestiary screen: kill count and habitats once the creature is known, then stats, description and drops after enough kills, and drop chances last. The bestiary needs no launch option; without `TERRARIADS_INVENTORY=1` the People tab shows only the bestiary. Verified on the Thor. A search box with its own keypad finds creatures you have already found by name, and a habitat list narrows the grid to creatures found in that habitat.

## Sounds and flashes

As in the Android companion, the panel plays the game's own interface sounds through the game's audio. Taps on buttons, tabs and slots tick, opening and closing the details page plays the menu open and close sounds, and picking up an item to drag it plays the grab sound. Set `TERRARIADS_UI_SOUNDS=0` before the launch wrapper to turn them off.

The panel's edges flash red when you take damage, green on a large heal and blue on a large mana change, fading within half a second. Set `TERRARIADS_FLASHES=0` to turn the flashes off.

## Biome backdrop (optional)

Set `TERRARIADS_BACKGROUND=1` before the launch wrapper to draw a backdrop behind the panel for where the player is, after the Android companion's biome scene. The bridge reports the biome (forest, jungle, snow, desert, ocean, corruption, crimson, hallow, mushroom, dungeon, space, underground, caverns, underworld), day or night, and rain. The panel draws the biome's sky colours with rolling hills on the surface, stars at night, rain streaks and rock below ground. It is dimmed, and the pages become see-through while the buttons, lists and slots keep their own panels. It repaints only when the surroundings change. Unlike upstream, it does not use the game's background textures yet. It is off by default until it has been looked at on the Thor.

## Map NPCs, bosses and block names

The Map tab shows town NPC heads and boss icons from the game's own textures, chosen with the same routines the game's map uses. Bosses get a health bar; worm bosses share one bar. Tap a head to see the NPC's name, or a boss for its name and life. Hold a finger still on the map for about half a second to see what is at that explored spot. Ores, trees, furniture and other map objects use the game's map hover names; plain blocks, walls and liquids fall back to the tile itself, named after the item that places it (for example "Dirt Block" or "Grass"), and open sky says "Sky". Unexplored spots say so. The NPC list is sent about once a second, only while the Map tab is open. Town NPC heads and long-press names were verified on the CachyOS Linux client. Boss icons and health bars still need a live check.

## Map spawn, bed and death markers

The map shows the world spawn, your bed when you have set one, and where you last died. It uses the game's own map icons, and tapping a marker names it.

## Map waypoints

The Map tab can mark up to 30 waypoints per world. Waypoints need no launch option and do not change the game or the save. **Mark here** drops one at the player's position. To place one anywhere on the map, tap **Mark** and then tap the map. Tap a waypoint to select it. The line under the map shows how far it is from the player in tiles, for example "W2 379 east, 81 up". Waypoints outside the current view appear as arrows on the edge of the map. **Delete** removes the selected waypoint. Waypoints are stored in `~/.local/share/terrariads-panel/waypoints.json`, keyed by the world's unique ID, so worlds with the same name stay separate. Marking, distances, deleting and keeping waypoints across a restart were verified on the CachyOS Linux client.

## Optional top-screen HUD hiding

Add `TERRARIADS_HIDE_HUD=1` before the launch wrapper to remove the HUD parts the panel already shows from the game screen: hearts, mana and buffs, the hotbar, the minimap, and NPC conversations and shops. To hide only some of them, list them instead, for example `TERRARIADS_HIDE_HUD=bars,minimap`. The names are `bars`, `hotbar`, `minimap` and `dialog`. With `dialog`, the game's conversation box is hidden while you talk to a town NPC, and so is the shop window (drawn together with the inventory) while a shop is open. The panel's Nearby tab shows both. Signs keep their dialog. The breath meter, the inventory, the fullscreen map, chat and boss bars stay visible. Hiding uses the game's own list of interface layers and changes no settings or saves. The HUD is hidden only in single-player worlds and while the panel is connected. It comes back within about five seconds if the panel closes or stops responding. Buffs cannot be cancelled with a right-click while they are hidden, but opening the inventory shows them again. Hiding and restoring the HUD were seen working on the CachyOS Linux client; the breath meter and the restore after the panel closes still need a focused check.

While the HUD is hidden, the controller's inventory button (Y) switches the panel to its next tab, in a loop, instead of opening the game's inventory. This matches the Android companion. The bridge closes the inventory in the same frame, before the game draws it. Opening chests, shops and NPC conversations works as usual, and so does the keyboard's inventory key. The bumpers already change the hotbar slot in the PC game, so they need nothing extra.

## Diagnostics

```bash
cat "$HOME/.local/share/Steam/steamapps/common/Terraria/TerrariaDS.log"
cat ~/.local/state/terrariads-steam/launcher.log
cat ~/.local/state/terrariads-steam/panel.log
```

Optional: set `TERRARIADS_PROFILE=1` before the launch wrapper to log average state extraction and map sampling timings plus sampled/reused patch counts every 15 seconds. Disable profiling for normal use.

Expected sequence: launcher reports CLR/bitness, game assembly, entry point, installed update hook and first state packet. In a world, the map should log the first explored map sent with preview/detail dimensions. If the launcher or hook fails, send both logs. Remove the added Steam launch options to return to the original game immediately; the extra files are not used in normal launch. Do not remove shared dependencies used by other mods.

## Development

Qt6 Core/Widgets/Network, libarchive and X11 development headers are required for the native panel.
```bash
cmake -S terraria-steam -B build -DCMAKE_BUILD_TYPE=Release
cmake --build build -j2
ctest --test-dir build --output-on-failure
dotnet build terraria-steam/vanilla/TerrariaDSLauncher.csproj -c Release
```

Roadmap: verify the inventory, equipment, trash, chest, crafting, item action, waypoint and HUD hiding controls on Proton and Thor, and refine the touch layout there. Measure map overhead with repeat vanilla and companion runs at matching route and capture lengths. Compared with the [Android companion](https://github.com/Skifchara/terraria-dualscreen-companion) this port still lacks, roughly in planned order:

1. The biome backdrop uses drawn colours and hills instead of the game's own background layers, and it is opt-in.

MIT license; Harmony is an external MIT-licensed dependency. Unofficial, unaffiliated with Re-Logic.

## Mac build through Machlator (Thor)

On the Thor the game's macOS depot (it has arm64 code) runs natively through the Machlator compatibility tool, without FEX. Pick **Machlator** under Terraria's Properties → Compatibility, then use:

```text
/var/home/armada/Games/Terraria-DS-Steam/launch.sh /usr/libexec/armada/armada-game-launch %command%
```

`launch.sh` turns on touch hotbar, inventory control and HUD hiding by default (`TERRARIADS_HOTBAR`, `TERRARIADS_INVENTORY`, `TERRARIADS_HIDE_HUD`; set one to `0` to turn it off) and notes misspelt `TERRARIADS_` options in `launcher.log`.

Install `TerrariaDS.exe`, `TerrariaDS.exe.config` and `Newtonsoft.Json.dll` from the `Terraria-DS-Steam-mac-bridge` CI artifact into `~/Games/Terraria-DS-Steam/mac-bridge/`. At every start `launch.sh`:

- points the bundle's `CFBundleExecutable` at the game's runtime (`Terraria.bin.osx`), because the bundle's own executable is a shell script that Machlator cannot run;
- puts `MacOS/osx` on the library path and links its libraries beside `Terraria.exe`;
- copies the runtime as `TerrariaDS.bin.osx`. MonoKickstart runs `<name>.exe` for `<name>.bin.osx`, so this copy starts `TerrariaDS.exe`, which runs the game's own entry point and ticks the shared telemetry from the public `Main.OnPreDraw` event, with no patching.

Steam updates and file checks undo these changes; the next start redoes them. `TERRARIADS_MAC=0` runs the plain game. The bridge logs to `~/.local/state/terrariads-steam/mac-bridge.log`. The Mac build keeps saves under the Machlator prefix (`compatdata/105600/machlator/home/Library/Application Support/Terraria`); on the Thor its `Players` and `Worlds` are links to `~/.local/share/Terraria`, so both builds share characters and worlds.

## Experimental Linux Steam bridge

The Steam Linux x86-64 Terraria depot runs through FEX on the Thor and directly on x86-64 desktop Linux. The bridge observes the game’s update loop through bundled Mono and shares the Proton bridge’s single-player telemetry for inventory, equipment, buffs, item details, vitals and the explored map. The original game files stay in place. The initial position probe was verified in a live world on CachyOS. The live desktop test confirmed state and map packets, and touchscreen-style hotbar selection worked. Thor verification is pending.

Install `run-client.sh`, `libterrariads-mono-probe.so`, `TerrariaDSLinuxProbe.dll` and `Newtonsoft.Json.dll` from the `Terraria-DS-Steam-linux-probe` CI artifact into `~/Games/Terraria-DS-Steam/linux-probe/` and its `launch.sh` into `~/Games/Terraria-DS-Steam/`. Run `chmod +x ~/Games/Terraria-DS-Steam/{launch.sh,linux-probe/run-client.sh}`.

On the Thor, select the Linux depot with the FEX compatibility tool and enable the second screen in Armada Control:

```text
TERRARIADS_LINUX=1 /var/home/armada/Games/Terraria-DS-Steam/launch.sh /usr/libexec/armada/armada-game-launch %command%
```

On desktop, prefer the Linux depot. The companion opens as a regular window and uses X11 or XWayland when available to keep keyboard focus with the game while you click the panel:

```text
TERRARIADS_LINUX=1 TERRARIADS_DESKTOP=1 TERRARIADS_SCALE=1 ~/Games/Terraria-DS-Steam/launch.sh %command%
```

Enter a single-player world. Check the Inventory, Equipment, and Map tabs and use `~/.local/state/terrariads-steam/linux-probe.log` to confirm startup and the first state and explored-map packets. The vanilla Linux client averaged 55.55 FPS in one 1280×720 Eco capture on the Thor. Benchmark the Linux bridge against that client path.

The [upstream Android companion](https://github.com/Skifchara/terraria-dualscreen-companion) is the feature reference for the Steam version. Hotbar selection plus inventory, equipment, trash, chest and crafting controls are opt-in. Next are verification of all inventory controls on Thor, followed by waypoints and optional top-screen HUD hiding.
