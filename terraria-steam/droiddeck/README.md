# TerrariaDS for DroidDeck

Shows the Steam version of Terraria's health, mana, buffs, hotbar and inventory on the bottom screen, as a
[DroidDeck](https://github.com/Droid-Deck/DroidDeck) companion package. Saves and Steam Cloud stay the game's own.
Single-player worlds only.

- Tap an item for its description and actions; a tap on the hotbar also selects it.
- Drag an item to move, swap or combine it. Drop it on Trash to throw it away.
- The game's own hearts, mana, buffs and hotbar are hidden while the page is open, and return when it closes.

## Install

1. `./build.sh` (needs the .NET SDK) makes `dist/terrariads-steam.ddcompanion`.
2. Copy it to `Download/DroidDeck/Companions` on the device.
3. In DroidDeck: bottom screen, More, Companions, Import at the end of the list, then turn it on for Terraria.
4. Start Terraria from Steam as usual, with the Windows version (Proton).

DroidDeck starts `TerrariaDSDroidDeck.exe` in place of `Terraria.exe`; it runs the unmodified game and reads it from
there. Turning the package off removes the file. To keep the game's own bars, set `TERRARIADS_HIDE_HUD=0` in the game's
environment. The log of the last launch is `terrariads.log` in the prefix's temporary folder.

## Develop

`python3 preview/serve.py --sample` opens the page in a PC browser with a made-up inventory.
The bridge is shared with the Linux and Mac panels: `../vanilla/Telemetry.cs`, with the DroidDeck link in `../vanilla/Link.cs`.
