using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace TerrariaDSVanilla
{
    // Town NPCs: the People list with the game's housing check and move-in, nearby NPCs to talk to,
    // the conversation with the game's own buttons, and the NPC's shop.
    public static partial class Telemetry
    {
        private static MethodInfo housingCheck, moveNpc, kickOut, closeChat, getChat, setTalk, dropItemCheck,
            closeWindows, worldRegion, interactionCondition, interactionText, interactionRun, interactionCoins,
            expectedPrice, buyItem, sellItem, addToShop, toAir, setDefaults, applyPrefix, sellbackAdd,
            coinsCount, priceText, soundById;
        private static object reachSettings;
        private static FieldInfo interactionList;
        private static bool[] townPets;
        private static bool townControl, shopControl;

        private static void ConfigureTown(Assembly game)
        {
            try
            {
                var npcType = game.GetType("Terraria.NPC");
                var playerType = game.GetType("Terraria.Player");
                var itemType = game.GetType("Terraria.Item");
                var worldGen = game.GetType("Terraria.WorldGen");
                housingCheck = main.GetMethod("PerformHousingCheck", Flags, null, new[] { typeof(int), typeof(int) }, null);
                moveNpc = main.GetMethod("TryMovingNPC", Flags, null, new[] { typeof(int), typeof(int), typeof(int) }, null);
                kickOut = worldGen?.GetMethod("kickOut", Flags, null, new[] { typeof(int) }, null);
                closeChat = main.GetMethod("CloseNPCChatOrSign", Flags, null, new[] { typeof(bool) }, null);
                getChat = npcType?.GetMethod("GetChat", Flags, null, Type.EmptyTypes, null);
                setTalk = playerType?.GetMethod("SetTalkNPC", Flags, null, new[] { typeof(int) }, null);
                dropItemCheck = playerType?.GetMethod("dropItemCheck", Flags, null, Type.EmptyTypes, null);
                closeWindows = game.GetType("Terraria.UI.IngameUIWindows")?.GetMethod("CloseAll", Flags, null, new[] { typeof(bool) }, null);
                var reach = game.GetType("Terraria.DataStructures.TileReachCheckSettings");
                reachSettings = reach?.GetField("Simple", Flags)?.GetValue(null);
                worldRegion = reach?.GetMethods(Flags).FirstOrDefault(m => m.Name == "GetWorldRegion" && m.GetParameters().Length == 6);
                var interactions = game.GetType("Terraria.GameContent.NPCInteractions");
                var interaction = game.GetType("Terraria.GameContent.NPCInteraction");
                interactionList = interactions?.GetField("All", Flags);
                interactionCondition = interaction?.GetMethod("Condition", Flags, null, Type.EmptyTypes, null);
                interactionText = interaction?.GetMethod("GetText", Flags, null, Type.EmptyTypes, null);
                interactionRun = interaction?.GetMethod("Interact", Flags, null, Type.EmptyTypes, null);
                interactionCoins = interaction?.GetMethod("TryAddCoins", Flags);
                townPets = game.GetType("Terraria.ID.NPCID+Sets")?.GetField("IsTownPet", Flags)?.GetValue(null) as bool[];
                townHead = townHead ?? game.GetType("Terraria.GameContent.TownNPCProfiles")?.GetMethod("GetHeadIndexSafe", Flags, null, new[] { npcType }, null);
                soundById = soundById ?? game.GetType("Terraria.Audio.SoundEngine")?.GetMethods(Flags).FirstOrDefault(m =>
                    m.Name == "PlaySound" && m.IsStatic && m.GetParameters().Length == 6 && m.GetParameters()[0].ParameterType == typeof(int));
                townControl = housingCheck != null && moveNpc != null && kickOut != null && closeChat != null && getChat != null &&
                    setTalk != null && closeWindows != null && reachSettings != null && worldRegion != null && interactionList != null &&
                    interactionCondition != null && interactionText != null && interactionRun != null && townHead != null;

                expectedPrice = playerType?.GetMethod("GetItemExpectedPrice", Flags);
                buyItem = playerType?.GetMethod("BuyItem", Flags, null, new[] { typeof(long), typeof(int) }, null);
                sellItem = playerType?.GetMethod("SellItem", Flags, null, new[] { itemType, typeof(int) }, null);
                addToShop = game.GetType("Terraria.Chest")?.GetMethod("AddItemToShop", Flags, null, new[] { itemType }, null);
                toAir = itemType?.GetMethod("TurnToAir", Flags, null, Type.EmptyTypes, null);
                setDefaults = itemType?.GetMethods(Flags).FirstOrDefault(m => m.Name == "SetDefaults" && m.GetParameters().Length == 2 &&
                    m.GetParameters()[0].ParameterType == typeof(int));
                applyPrefix = itemType?.GetMethod("Prefix", Flags, null, new[] { typeof(int) }, null);
                sellbackAdd = Static("shopSellbackHelper")?.GetType().GetMethod("Add", Flags, null, new[] { itemType }, null);
                coinsCount = game.GetType("Terraria.Utils")?.GetMethod("CoinsCount", Flags, null, new[] { itemType.MakeArrayType(), typeof(int[]) }, null);
                priceText = game.GetType("Terraria.GameContent.UI.CustomCurrencyManager")?.GetMethod("GetPriceText", Flags);
                shopControl = townControl && expectedPrice != null && buyItem != null && sellItem != null && addToShop != null &&
                    toAir != null && setDefaults != null && applyPrefix != null && sellbackAdd != null && getItem != null;
            }
            catch (Exception ex) { townControl = shopControl = false; log("Town NPC control failed: " + ex.Message); }
            log("Town NPCs: " + (townControl ? "housing and conversations enabled" : "unavailable") +
                (shopControl ? ", shops enabled" : ""));
        }

        private static void PlaySoundId(int type)
        {
            if (soundById == null) return;
            var parameters = soundById.GetParameters();
            var call = new object[parameters.Length];
            call[0] = type;
            for (int i = 1; i < call.Length; i++) call[i] = parameters[i].DefaultValue;
            soundById.Invoke(null, call);
        }

        private static Array Npcs() => Static("npc") as Array;

        private static object TownNpc(Dictionary<string, object> request, out int index)
        {
            index = Int(request["npc"]);
            var npcs = Npcs();
            if (npcs == null || index < 0 || index >= npcs.Length) return null;
            var npc = npcs.GetValue(index);
            return Bool(Read(npc, "active")) && Bool(Read(npc, "townNPC")) && Int(Read(npc, "type")) == Int(request["type"]) ? npc : null;
        }

        private static int NpcHead(object npc)
        {
            try { return townHead == null ? 0 : Int(townHead.Invoke(null, new[] { npc })); } catch { return 0; }
        }

        // Old Man, Traveling Merchant and Skeleton Merchant never take a house.
        private static bool Wanders(int type) => type == 37 || type == 368 || type == 453;

        private static void SendPeople(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            var npcs = Npcs();
            if (id <= 0 || npcs == null) return;
            var list = new List<object>();
            int limit = Math.Min(npcs.Length, Int(Static("maxNPCs")) > 0 ? Int(Static("maxNPCs")) : npcs.Length);
            for (int i = 0; i < limit && list.Count < 60; i++)
            {
                var npc = npcs.GetValue(i);
                if (!Bool(Read(npc, "active")) || !Bool(Read(npc, "townNPC"))) continue;
                int type = Int(Read(npc, "type"));
                list.Add(new { npc = i, type, name = Str(Read(npc, "GivenOrTypeName")), role = Str(Read(npc, "TypeName")),
                    head = NpcHead(npc), homeless = Bool(Read(npc, "homeless")), homeX = Int(Read(npc, "homeTileX")),
                    homeY = Int(Read(npc, "homeTileY")), pet = townPets != null && type < townPets.Length && townPets[type],
                    wanders = Wanders(type) });
            }
            SendPacket(new { version = 1, kind = "people", token, requestId = id, people = list, control = townControl });
        }

        // The newest chat lines since 'head', oldest first, as the game printed them.
        private static IList ChatMessages() => Read(Static("chatMonitor"), "_messages") as IList;
        private static List<string> ChatSince(object head)
        {
            var lines = new List<string>();
            var messages = ChatMessages();
            for (int i = 0; messages != null && i < messages.Count && i < 20; i++)
            {
                var message = messages[i];
                if (ReferenceEquals(message, head)) break;
                lines.Add(Str(Read(message, "OriginalText")));
            }
            lines.Reverse();
            return lines;
        }

        private static void PlayerTile(object player, out int x, out int y)
        {
            var center = Read(player, "Center");
            x = (int)(Convert.ToSingle(Read(center, "X")) / 16f);
            y = (int)(Convert.ToSingle(Read(center, "Y")) / 16f);
        }

        // Room check and move-in at the player's position, through the game's housing menu routines.
        private static void Housing(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            string action = Str(request["action"]);
            if (!townControl || id <= 0) return;
            var messages = ChatMessages();
            object head = messages != null && messages.Count > 0 ? messages[0] : null;
            PlayerTile(player, out int x, out int y);
            string reason = Bool(Read(player, "dead")) ? "busy" : null;
            bool ok = false;
            if (reason == null && action == "check")
            {
                housingCheck.Invoke(Static("instance"), new object[] { x, y });
                var printed = ChatSince(head);
                string suitable = Str(Read((Read(lang, null, "inter") as Array)?.GetValue(39), "Value"));
                ok = printed.Count > 0 && printed[printed.Count - 1] == suitable;
                SendPacket(new { version = 1, kind = "housing_result", token, requestId = id, action, ok, lines = printed });
                return;
            }
            int index = -1;
            var npc = reason == null ? TownNpc(request, out index) : null;
            if (reason == null && npc == null) reason = "changed";
            else if (reason == null && action == "move")
            {
                if (Wanders(Int(Read(npc, "type")))) reason = "rules";
                else
                {
                    // A refused room prints the reason to chat; a successful move prints nothing.
                    moveNpc.Invoke(Static("instance"), new object[] { x, y, index });
                    ok = ChatSince(head).Count == 0 && !Bool(Read(npc, "homeless"));
                }
            }
            else if (reason == null && action == "evict")
            {
                if (Bool(Read(npc, "homeless"))) reason = "rules";
                else { kickOut.Invoke(null, new object[] { index }); PlaySoundId(12); ok = Bool(Read(npc, "homeless")); }
            }
            else if (reason == null) reason = "slot";
            SendPacket(new { version = 1, kind = "housing_result", token, requestId = id, action, ok = reason == null && ok,
                reason = reason ?? "", lines = ChatSince(head) });
        }

        private static bool InTalkRange(object player, object npc)
        {
            var args = new object[] { player, 0, 0, 0, 0, 0 };
            worldRegion.Invoke(reachSettings, args);
            int lx = Int(args[1]), ly = Int(args[2]), hx = Int(args[3]), hy = Int(args[4]);
            var position = Read(npc, "position");
            int nx = (int)Convert.ToSingle(Read(position, "X")), ny = (int)Convert.ToSingle(Read(position, "Y"));
            int w = Int(Read(npc, "width")), h = Int(Read(npc, "height"));
            return nx < hx && lx < nx + w && ny < hy && ly < ny + h;
        }

        // Town NPCs close enough to talk to, as the game's right-click allows.
        private static void WriteTown(object player, Dictionary<string, object> payload)
        {
            if (!townControl) return;
            try
            {
                var npcs = Npcs();
                var nearby = new List<object>();
                bool canTalk = !Bool(Read(player, "dead")) && !Bool(Read(player, "stinky"));
                int limit = Math.Min(npcs.Length, Int(Static("maxNPCs")) > 0 ? Int(Static("maxNPCs")) : npcs.Length);
                for (int i = 0; canTalk && i < limit && nearby.Count < 12; i++)
                {
                    var npc = npcs.GetValue(i);
                    if (!Bool(Read(npc, "active")) || !Bool(Read(npc, "townNPC")) || !InTalkRange(player, npc)) continue;
                    nearby.Add(new { npc = i, type = Int(Read(npc, "type")), name = Str(Read(npc, "GivenOrTypeName")),
                        role = Str(Read(npc, "TypeName")), head = NpcHead(npc) });
                }
                payload["nearby"] = nearby;
                payload["townControl"] = true;
                int talk = Int(Read(player, "talkNPC"));
                if (talk < 0 || talk >= npcs.Length) return;
                var talker = npcs.GetValue(talk);
                var buttons = new List<object>();
                var all = interactionList.GetValue(null) as IList;
                for (int i = 0; all != null && i < all.Count; i++)
                {
                    var button = all[i];
                    if (!Bool(interactionCondition.Invoke(button, null))) continue;
                    int coins = 0;
                    if (interactionCoins != null)
                    {
                        var parameters = interactionCoins.GetParameters();
                        var args = new object[] { Activator.CreateInstance(parameters[0].ParameterType.GetElementType()), 0 };
                        if (Bool(interactionCoins.Invoke(button, args))) coins = Int(args[1]);
                    }
                    buttons.Add(new { id = i, text = Str(interactionText.Invoke(button, null)), coins,
                        kind = button.GetType().Name });
                }
                int shop = Int(Static("npcShop"));
                payload["talk"] = new { npc = talk, type = Int(Read(talker, "type")), name = Str(Read(talker, "GivenOrTypeName")),
                    role = Str(Read(talker, "TypeName")), head = NpcHead(talker), text = Str(Static("npcChatText")), buttons,
                    shop = shopControl ? shop : 0 };
                if (shopControl && shop > 0) WriteShop(player, payload, shop);
            }
            catch (Exception ex)
            {
                townControl = shopControl = false;
                log("Town NPC telemetry disabled: " + (ex.InnerException ?? ex).Message);
            }
        }

        private static Array ShopItems(int shop)
        {
            var shops = Read(Static("instance"), "shop") as Array;
            return shops == null || shop <= 0 || shop >= shops.Length ? null : Read(shops.GetValue(shop), "item") as Array;
        }

        private static long BuyPrice(object player, object item)
        {
            var args = new object[] { item, 0L, 0L };
            expectedPrice.Invoke(player, args);
            return Convert.ToInt64(args[2]);
        }

        private static long Savings(object player)
        {
            if (coinsCount == null) return -1;
            long total = Convert.ToInt64(coinsCount.Invoke(null, new object[] { Read(player, "inventory"), new[] { 58, 57, 56, 55, 54 } }));
            foreach (var bank in new[] { "bank", "bank2", "bank3", "bank4" })
                total += Convert.ToInt64(coinsCount.Invoke(null, new object[] { Read(Read(player, bank), "item"), new int[0] }));
            return total;
        }

        private static void WriteShop(object player, Dictionary<string, object> payload, int shop)
        {
            var items = ShopItems(shop);
            if (items == null) return;
            var animations = Static("itemAnimations") as Array;
            var list = new List<object>();
            for (int i = 0; i < items.Length; i++)
            {
                var item = items.GetValue(i);
                if (IsAir(item)) continue;
                int type = Int(Read(item, "type")), currency = Int(Read(item, "shopSpecialCurrency"));
                long price = BuyPrice(player, item);
                string custom = "";
                if (currency != -1 && priceText != null)
                {
                    var lines = new string[4];
                    var args = new object[] { currency, lines, 0, price };
                    priceText.Invoke(null, args);
                    custom = lines[0] ?? "";
                }
                list.Add(new { slot = i, type, name = Str(Read(item, "Name")), rare = Int(Read(item, "rare")),
                    stack = Bool(Read(item, "buyOnce")) ? Int(Read(item, "stack")) : 0, price, currency, priceText = custom,
                    frames = AnimationFrames(animations, type) });
            }
            payload["shop"] = new { index = shop, items = list, money = Savings(player) };
        }

        private static void Talk(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            string action = Str(request["action"]);
            if (!townControl || id <= 0) return;
            string reason = Bool(Read(player, "dead")) ? "busy" : null;
            if (reason == null && action == "start")
            {
                var npc = TownNpc(request, out int index);
                if (npc == null) reason = "changed";
                else if (!InTalkRange(player, npc) || Bool(Read(player, "stinky"))) reason = "far";
                else if (Int(Read(player, "talkNPC")) != index)
                {
                    // The game's right-click on a town NPC.
                    closeWindows.Invoke(null, new object[] { true });
                    dropItemCheck?.Invoke(player, null);
                    setTalk.Invoke(player, new object[] { index });
                    (Member(main, "npcChatText") as FieldInfo)?.SetValue(null, Str(getChat.Invoke(npc, null)));
                    PlaySoundId(24);
                }
            }
            else if (reason == null && action == "button")
            {
                var all = interactionList.GetValue(null) as IList;
                int button = Int(request["button"]);
                if (Int(Read(player, "talkNPC")) < 0) reason = "closed";
                else if (all == null || button < 0 || button >= all.Count || !Bool(interactionCondition.Invoke(all[button], null)) ||
                    Str(interactionText.Invoke(all[button], null)) != Str(request["text"])) reason = "changed";
                else interactionRun.Invoke(all[button], null);
            }
            else if (reason == null && action == "close")
            {
                if (Int(Read(player, "talkNPC")) >= 0) closeChat.Invoke(null, new object[] { false });
            }
            else if (reason == null) reason = "slot";
            InventoryResult(id, "talk", reason);
        }

        private static string ShopCheck(object player, out Array items)
        {
            items = null;
            if (!shopControl) return "slot";
            int shop = Int(Static("npcShop"));
            if (Int(Read(player, "talkNPC")) < 0 || shop <= 0) return "closed";
            items = ShopItems(shop);
            return items == null ? "closed" : InventoryBusy(player, Read(player, "inventory") as Array);
        }

        // Buying follows the game's shop click, but the item goes to the inventory instead of the cursor.
        private static void ShopBuy(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), slot = Int(request["slot"]);
            if (id <= 0) return;
            string reason = ShopCheck(player, out Array items);
            if (reason == null && (slot < 0 || slot >= items.Length)) reason = "slot";
            if (reason == null)
            {
                var item = items.GetValue(slot);
                int type = Int(Read(item, "type"));
                if (IsAir(item) || type != Int(request["type"])) reason = "changed";
                else
                {
                    var bought = Activator.CreateInstance(item.GetType());
                    setDefaults.Invoke(bought, new object[] { type, setDefaults.GetParameters()[1].DefaultValue });
                    int prefix = Int(Read(item, "prefix"));
                    if (prefix != 0) applyPrefix.Invoke(bought, new object[] { prefix });
                    var stack = bought.GetType().GetField("stack", Flags);
                    stack?.SetValue(bought, 1);
                    if (!Bool(canTakeItem.GetValue(itemSpace.Invoke(player, new[] { bought }), null))) reason = "full";
                    else if (!Bool(buyItem.Invoke(player, new object[] { BuyPrice(player, item), Int(Read(item, "shopSpecialCurrency")) })))
                        reason = "money";
                    else
                    {
                        PlaySoundId(Int(Read(item, "value")) > 0 ? 18 : 7);
                        if (!Bool(Read(item, "buyOnce")) && Int(Read(item, "shopSpecialCurrency")) == -1) sellbackAdd.Invoke(Static("shopSellbackHelper"), new[] { item });
                        if (Bool(Read(item, "buyOnce")))
                        {
                            int left = Int(Read(item, "stack")) - 1;
                            stack?.SetValue(item, left);
                            if (left <= 0) setDefaults.Invoke(item, new object[] { 0, setDefaults.GetParameters()[1].DefaultValue });
                        }
                        var rest = getItem.Invoke(player, new[] { bought, quickTransfer });
                        if (!IsAir(rest) && IsAir(Static("mouseItem"))) (Member(main, "mouseItem") as FieldInfo)?.SetValue(null, rest);
                    }
                }
            }
            InventoryResult(id, "buy", reason);
        }

        // Selling is the game's shift-click into an open shop.
        private static void ShopSell(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), slot = Int(request["slot"]);
            if (id <= 0) return;
            string reason = ShopCheck(player, out _);
            var inventory = Read(player, "inventory") as Array;
            if (reason == null && (slot < 0 || slot >= 50)) reason = "slot";
            if (reason == null)
            {
                var item = inventory.GetValue(slot);
                int type = Int(Read(item, "type"));
                if (IsAir(item) || type != Int(request["type"])) reason = "changed";
                else if (Bool(Read(item, "favorited"))) reason = "favorite";
                else if (type >= 71 && type <= 74) reason = "rules";
                else
                {
                    var shop = (Read(Static("instance"), "shop") as Array).GetValue(Int(Static("npcShop")));
                    bool sold = Bool(sellItem.Invoke(player, new object[] { item, -1 }));
                    if (!sold && Int(Read(item, "value")) != 0) reason = "rules";
                    else
                    {
                        addToShop.Invoke(shop, new[] { item });
                        toAir.Invoke(item, null);
                        PlaySoundId(sold ? 18 : 7);
                    }
                }
            }
            InventoryResult(id, "sell", reason);
        }
    }
}
