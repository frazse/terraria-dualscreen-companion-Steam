using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace TerrariaDSVanilla
{
    // Chat log, sending chat and emotes through the game's own single-player routines.
    public static partial class Telemetry
    {
        private static MethodInfo parseChat, createMessage, processMessage, playerEmote, emojiName;
        private static object chatCommands, emoteMenu;
        private static MethodInfo[] emoteGroups;
        private static string[] emoteGroupKeys;
        private static MethodInfo languageText;
        private static int emoteSheetRows;
        private static bool chatControl;
        private const int MaxChatLength = 200;

        // The panel's interface sounds, played through the game's audio as in the Android
        // companion: tick for taps, open/close for pages, grab when an item is picked up.
        private static bool uiSounds;
        private static long lastUiSound = -1000;

        private static void PlayUiSound(Dictionary<string, object> request)
        {
            if (!uiSounds || soundById == null || Bool(Static("gameMenu"))) return;
            long now = Clock.ElapsedMilliseconds;
            if (now - lastUiSound < 40) return;
            string name = Str(request["sound"]);
            int id = name == "tick" ? 12 : name == "open" ? 10 : name == "close" ? 11 : name == "grab" ? 7 : -1;
            if (id < 0) return;
            lastUiSound = now;
            PlaySoundId(id);
        }

        private static void ConfigureChat(Assembly game)
        {
            uiSounds = Environment.GetEnvironmentVariable("TERRARIADS_UI_SOUNDS") != "0";
            soundById = soundById ?? game.GetType("Terraria.Audio.SoundEngine")?.GetMethods(Flags).FirstOrDefault(m =>
                m.Name == "PlaySound" && m.IsStatic && m.GetParameters().Length == 6 && m.GetParameters()[0].ParameterType == typeof(int));
            try
            {
                var manager = game.GetType("Terraria.UI.Chat.ChatManager");
                parseChat = manager?.GetMethods(Flags).FirstOrDefault(m => m.Name == "ParseMessage" && m.GetParameters().Length == 2 &&
                    m.GetParameters()[0].ParameterType == typeof(string));
                languageText = game.GetType("Terraria.Localization.Language")?.GetMethod("GetText", Flags, null, new[] { typeof(string) }, null);
                chatCommands = manager?.GetField("Commands", Flags)?.GetValue(null);
                createMessage = chatCommands?.GetType().GetMethod("CreateOutgoingMessage", Flags, null, new[] { typeof(string) }, null);
                processMessage = chatCommands?.GetType().GetMethods(Flags).FirstOrDefault(m => m.Name == "ProcessIncomingMessage" && m.GetParameters().Length == 2);
                var bubble = game.GetType("Terraria.GameContent.UI.EmoteBubble");
                playerEmote = bubble?.GetMethod("MakeLocalPlayerEmote", Flags, null, new[] { typeof(int) }, null);
                emoteSheetRows = Int(bubble?.GetField("EMOTE_SHEET_VERTICAL_FRAMES", Flags)?.GetValue(null));
                emojiName = lang?.GetMethod("GetEmojiName", Flags, null, new[] { typeof(int) }, null);
                // The game's emote menu decides which emotes are offered, including those unlocked by progress.
                var menuType = game.GetType("Terraria.GameContent.UI.States.UIEmotesMenu");
                var groups = new[] { "General", "RPS", "Items", "BiomesAndEvents", "TownNPCs", "Critters", "Bosses" };
                emoteGroups = groups.Select(g => menuType?.GetMethod("GetEmotes" + g, Flags, null, Type.EmptyTypes, null)).ToArray();
                emoteGroupKeys = groups.Select(g => "UI.EmoteCategory" + g).ToArray();
                if (menuType != null && emoteGroups.All(m => m != null)) emoteMenu = Activator.CreateInstance(menuType);
                chatControl = parseChat != null && createMessage != null && processMessage != null;
            }
            catch (Exception ex) { chatControl = false; emoteMenu = null; log("Chat setup failed: " + (ex.InnerException ?? ex).Message); }
            log("Chat: " + (chatControl ? "log and sending enabled" : "unavailable") +
                (emoteMenu != null && playerEmote != null ? ", emotes enabled" : ""));
        }

        private static string Hex(object color) =>
            string.Format("#{0:x2}{1:x2}{2:x2}", Int(Read(color, "R")), Int(Read(color, "G")), Int(Read(color, "B")));

        // The newest lines, oldest first, split into coloured runs as the game draws them;
        // item tags become the item's name.
        private static void SendChatLog(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            if (!chatControl || id <= 0) return;
            var messages = ChatMessages();
            var lines = new List<object>();
            for (int i = 0; messages != null && i < messages.Count && i < 60; i++)
            {
                var message = messages[i];
                var color = Read(message, "_color");
                var runs = new List<object>();
                var snippets = parseChat.Invoke(null, new[] { Str(Read(message, "OriginalText")), color }) as IList;
                for (int j = 0; snippets != null && j < snippets.Count; j++)
                {
                    string text = Str(Read(snippets[j], "Text"));
                    if (text.Length > 0) runs.Add(new { text, color = Hex(Read(snippets[j], "Color")) });
                }
                lines.Add(runs);
            }
            lines.Reverse();
            while (true)
            {
                var packet = new { version = 1, kind = "chat_log", token, requestId = id, lines };
                if (System.Text.Encoding.UTF8.GetByteCount(Encode(packet)) <= 60000 || lines.Count <= 1) { SendPacket(packet); return; }
                lines.RemoveRange(0, lines.Count / 4 + 1);
            }
        }

        // The game's chat box Enter in single-player: commands such as /roll and /emote work, debug commands do not.
        private static void SendChat(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            if (!chatControl || id <= 0) return;
            string text = Str(request["text"]).Replace("\r", " ").Replace("\n", " ").Trim();
            string reason = text.Length == 0 ? "empty" : text.Length > MaxChatLength ? "long" : null;
            if (reason == null)
            {
                var message = createMessage.Invoke(chatCommands, new object[] { text });
                processMessage.Invoke(chatCommands, new[] { message, (object)Int(Static("myPlayer")) });
            }
            InventoryResult(id, "chat", reason);
        }

        private static List<int> UnlockedEmotes(int group) =>
            emoteGroups[group].Invoke(emoteMenu, null) as List<int> ?? new List<int>();

        private static void SendEmotes(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            if (emoteMenu == null || playerEmote == null || id <= 0) return;
            var groups = new List<object>();
            for (int g = 0; g < emoteGroups.Length; g++)
            {
                var list = UnlockedEmotes(g);
                if (list.Count == 0) continue;
                var emotes = list.Select(e => new { id = e, name = emojiName == null ? "" : Str(Read(emojiName.Invoke(null, new object[] { e }), "Value")) }).ToList();
                string name = languageText == null ? "" : Str(Read(languageText.Invoke(null, new object[] { emoteGroupKeys[g] }), "Value"));
                groups.Add(new { name, emotes });
            }
            SendPacket(new { version = 1, kind = "emotes", token, requestId = id, groups, sheetRows = emoteSheetRows });
        }

        private static void Emote(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), emote = Int(request["emote"]);
            if (emoteMenu == null || playerEmote == null || id <= 0) return;
            string reason = Bool(Read(player, "dead")) ? "busy" : null;
            if (reason == null && !Enumerable.Range(0, emoteGroups.Length).Any(g => UnlockedEmotes(g).Contains(emote))) reason = "rules";
            if (reason == null) playerEmote.Invoke(null, new object[] { emote });
            InventoryResult(id, "emote", reason);
        }
    }
}
