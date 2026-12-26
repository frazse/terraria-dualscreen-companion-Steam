# TerrariaDS for DroidDeck

Shows the Steam version of Terraria's inventory, equipment, crafting, map, town, bestiary, chests, shops and chat on the
bottom screen, as a [DroidDeck](https://github.com/Droid-Deck/DroidDeck) companion package. Saves and Steam Cloud stay
the game's own. Single-player worlds only.

- Tap an item for its stats, description and actions; hold it for a quick look; tap twice to split a stack. A tap on the
  hotbar, which is on every tab, also selects the item.
- Drag an item to move, swap or combine it, or onto a tab to open that tab with it. Drag it to an edge of the screen:
  top drops it, bottom uses or equips it, left marks it as favourite, right trashes it.
- Inventory: category filters and search. Equipment: armor sets, vanity, dyes, pets, mounts, and the eye that hides an
  accessory.
- Craft: what an item does and what it needs; hold Craft to keep crafting. Banners claims banners, Guide looks up how
  anything is made and what it is used for.
- Map: drag, pinch, hold for a block's name. Marks are kept per world.
- People: check a room, move townsfolk in and out, and the bestiary with filters, stats and drops.
- Chest and Nearby open by themselves when the game opens a chest or a conversation.
- Tap life and mana to switch between bars and hearts. Tap an effect to see its time left or end it.
- Chat shows the log, sends messages and has the emotes. Pause pauses the game.
- The controller's inventory button (Y) goes to the next tab instead of opening the game's inventory.
- The game's own hearts, mana, buffs, hotbar, minimap, conversations and shops are hidden while the page is open, and
  return when it closes. The HUD button shows or hides them.

Pictures, the lettering and the scenery are read from the running game when the page needs them; the package contains
no game files.

## Install

1. `./build.sh` (needs the .NET SDK) makes `dist/terrariads-steam.ddcompanion`.
2. Copy it to `Download/DroidDeck/Companions` on the device.
3. In DroidDeck: bottom screen, More, Companions, Import at the end of the list, then turn it on for Terraria.
4. Start Terraria from Steam as usual, with the Windows version (Proton).

DroidDeck starts `TerrariaDSDroidDeck.exe` in place of `Terraria.exe`; it runs the unmodified game and reads it from
there. Turning the package off removes the file. To keep the game's own bars, set `TERRARIADS_HIDE_HUD=0` in the game's
environment. The log of the last launch is `terrariads.log` in the prefix's temporary folder.

## Develop

`python3 preview/serve.py --sample` opens the page in a PC browser with a made-up inventory. Add
`--art <Terraria>/Content` to show it with the pictures and font of an installed game.
The bridge is shared with the Linux and Mac panels: `../vanilla/Telemetry.cs`, with the DroidDeck link in
`../vanilla/Link.cs` and pictures and font in `../vanilla/Art.cs`.
