# Pending live checks

Things built but not yet checked in the real game. Desktop checks run on CachyOS with the game and panel as two windows (`TERRARIADS_DESKTOP=1`). Restart the game from Steam after installing a new build. Tick an item and move it into the README once it is confirmed.

Launch options used for desktop testing:

```
TERRARIADS_LINUX=1 TERRARIADS_DESKTOP=1 TERRARIADS_SCALE=1 TERRARIADS_HOTBAR=1 TERRARIADS_INVENTORY=1 TERRARIADS_HIDE_HUD=1 ~/Games/Terraria-DS-Steam/launch.sh %command%
```

## Desktop (CachyOS)

- [ ] **End buff:** drink a potion with a timed buff, tap the buff, tap End buff. Debuffs show no button.
- [ ] **Banners:** after killing 50 of one creature, Craft tab → Banners lists it; Claim 1 and Claim all put banners in the inventory, not on the cursor.
- [x] **Hold to craft:** (verified on Thor) hold Craft 1 on something you can make many of (torches); it keeps crafting until released.
- [x] **Recipe lookup links:** (verified on Thor) Details → Recipes shows item icons; tapping a result opens its own recipes.
- [ ] **Boss icons:** during a boss fight the map shows its icon and a health bar; tapping it shows name and life.
- [ ] **Breath meter:** with HUD hiding on, dive underwater; the breath bubbles still show on the game screen.
- [ ] **Panel font:** the info chips under the buffs, the Details page and the recipe lookup now use the same larger font as the rest of the panel.
- [x] **People tab:** (verified on Thor) lists your town NPCs with heads; homeless ones are yellow; housed ones show their home's direction from you.
- [x] **Check room here:** (verified on Thor) inside a valid house the panel says the housing is suitable and the game outlines the room; in a bad spot it says what is missing.
- [x] **Move in / Move out:** (verified on Thor) move a homeless NPC into the room you stand in; then Move out makes them homeless again.
- [x] **Nearby → Talk:** (verified on Thor) walk up to an NPC; the Nearby tab appears; Talk opens the conversation in the game and on the panel.
- [x] **Conversation buttons:** (verified on Thor) the panel shows the same buttons as the game (Shop, Happiness, Close …); the Nurse's Heal shows its price; buttons work.
- [x] **Talking in the game:** (verified on Thor) right-clicking an NPC in the game switches the panel to the Nearby tab.
- [x] **Shop:** (verified on Thor) Shop lists the stock with prices and your money; Buy 1 puts the item in the inventory, not the cursor; holding Buy 1 repeats; not enough money is reported.
- [x] **Sell:** (verified on Thor) with a shop open, Inventory shows Sell instead of Trash; selling pays you and the item can be bought back from the shop.
- [x] **Chat log:** (verified on Thor, Linux client under FEX) the Chat tab shows recent chat lines in the game's colours, such as NPC arrivals; item links show the item name.
- [x] **Send chat:** (verified on Thor, Linux client under FEX) type with the panel keyboard (Shift capitalises one letter) and Send; the message appears in the game's chat. Try `/roll`.
- [x] **Emotes:** (verified on Thor) Emotes shows the groups; boss emotes appear only for bosses you have beaten; tapping one shows the bubble over your character.
- [x] **Bestiary grid:** (verified on Thor) People → Bestiary shows portraits in the game's order, silhouettes for unfound creatures and "Found X of Y" matching the game's bestiary.
- [x] **Bestiary filters:** (verified on Thor) Enemies, Bosses, Critters, Town and Found each narrow the grid.
- [x] **Bestiary entry:** (verified on Thor) tap a slime: kills, habitats, stats, description and drops match the game's bestiary page; drop chances show only when the game shows them.
- [x] **Details text:** (verified on Thor) after a Recipes page, an item's Details text is plain, with no link underlining.
- [x] **Touch scrolling:** (verified on Thor) drag a list (People, Nearby, Shop, Recipes, Bestiary) with a finger; the row you started on is not selected and the list stays where you left it. A tap still selects, and tapping a flicking list only stops it.
- [ ] **Map fills its box:** Follow and zoomed views fill the whole map box with no bars at the sides; panning, pinch zoom and waypoints still land where you touch. The full-world view keeps the world's shape.
- [ ] **Drag to move:** drag an inventory item onto another slot (empty, another item, a matching stack, the trash slot); it moves, swaps or combines like **Move**. A short tap still just selects.
- [ ] **Drag onto tabs:** drag an accessory onto the Equipment tab to equip it, an equipped item onto the Inventory tab to unequip it. With a chest open, drag onto Chest to store and from the Chest tab's grid onto Inventory to take. With a shop open, drag onto Nearby to sell. The caption above your finger matches what happens.
- [ ] **Drag caption:** while dragging, the caption sits above the item icon, well clear of the fingertip; near the tab bar it moves beside the finger.
- [ ] **Permanent upgrades:** tap a Mana Crystal or Life Crystal, tap **Use**: max mana/life rises like using it in the game, one item is consumed, the sound plays. At the limit the panel says Terraria will not use it.
- [ ] **Edge gestures:** drag an inventory item and hold it at an edge until it glows: top drops it, bottom uses/equips it (potion, crystal, accessory), right sends it to the trash slot, left toggles the ★. Sweeping past an edge without stopping does nothing.
- [ ] **Double-tap split:** double-tap a stack of 2 or more; half moves to the first free slot.
- [ ] **Reforge lines:** Details of a reforged weapon or accessory lists the same +/- lines as the game's tooltip, green and red.
- [ ] **Y cycles tabs:** with the HUD hidden and a controller, press Y in normal play: the panel moves to the next tab and the game's inventory does not appear. With a chest or shop open, Y closes it as usual. Esc on a keyboard still opens the inventory.
- [ ] **Hidden conversation:** with the HUD hidden, talk to a town NPC: the game's dialog box does not appear on the top screen, the panel shows it; open the shop: the game's shop and inventory stay hidden while the panel's shop works. Reading a sign still shows its text in the game.
- [ ] **Interface sounds:** button, tab and slot taps tick through the game's audio; Details open/close play the menu sounds; starting a drag plays the grab sound. Never doubled or delayed.
- [ ] **Flashes:** taking damage flashes the panel edges red; a healing potion green; casting a spell or drinking a mana potion blue. Respawning does not flash.
- [ ] **Filter chips:** Inventory → Weapons / Tools / Armour / Potions / Blocks dims other backpack items; All clears it.
- [ ] **Stack to chests:** with nothing selected and no chest open, Stack to chests moves matching items into nearby chests like the game's button.
- [ ] **Map markers:** the world spawn, your bed and your last death show with the game's icons; tapping one names it.
- [ ] **Bestiary search:** Keys → type part of a found creature's name; the grid narrows to matches.
- [ ] **Bestiary habitats:** the habitat list holds the habitats of found creatures (Surface, Jungle …); picking one narrows the grid.
- [ ] **Item lookup:** Craft → Keys, type "bar", Look up: matching items with icons; tapping one shows what makes it and what it is used in. Talking to the Guide shows Recipe lookup, which opens Craft with the keypad.
- [ ] **Biome backdrop:** with `TERRARIADS_BACKGROUND=1`, the panel shows a sky for the biome you are in (try forest, jungle, snow, underground, night, rain); text, buttons and slots stay readable; the Details page is opaque.
- [ ] **HUD restore:** close the panel; within about five seconds the game's own bars, hotbar and minimap come back.

## Thor (Proton and Linux client)

Everything listed under the CachyOS checks in the README still needs a run on the AYN Thor.
- [ ] Shop **Details**: pick a shop item and tap Details; the item's stats and tooltip appear.
- [ ] Mac build through Machlator on the Thor: game, panel, inventory drag and drop and Nearby work.
