using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace TerrariaDSVanilla
{
    // The game's bestiary: entries with the unlock level, kill count, stats, habitats and drops,
    // each part shown under the same unlock rules as the game's bestiary screen.
    public static partial class Telemetry
    {
        private static MethodInfo killCountByNpc, languageValue;
        private static bool bestiaryUnsupported;
        private const int BestiaryPage = 250;

        // A generic Dictionary enumerates as KeyValuePair, so read it through IDictionaryEnumerator.
        private static Dictionary<int, object> NpcSamples()
        {
            var samples = lang?.Assembly.GetType("Terraria.ID.ContentSamples")?.GetField("NpcsByNetId", Flags)?.GetValue(null) as IDictionary;
            if (samples == null) return null;
            var result = new Dictionary<int, object>();
            var entry = samples.GetEnumerator();
            while (entry.MoveNext()) result[Int(entry.Key)] = entry.Value;
            return result;
        }

        private static IList BestiaryEntries() => Read(Static("BestiaryDB"), "Entries") as IList;

        private static int UnlockLevel(object entry)
        {
            // Providers differ per entry (enemy, critter, town NPC), so the method is looked up on each.
            var provider = Read(entry, "UIInfoProvider");
            var info = provider == null ? null : provider.GetType().GetMethod("GetEntryUICollectionInfo", Flags, null, Type.EmptyTypes, null)?.Invoke(provider, null);
            return Convert.ToInt32(Read(info, "UnlockState"));
        }

        private static object InfoElement(object entry, string typeName) =>
            (Read(entry, "Info") as IList)?.Cast<object>().FirstOrDefault(e => e.GetType().Name == typeName);

        private static int KillCount(object sample)
        {
            var kills = Read(Static("BestiaryTracker"), "Kills");
            if (killCountByNpc == null) killCountByNpc = kills?.GetType().GetMethods(Flags).FirstOrDefault(m =>
                m.Name == "GetKillCount" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == sample.GetType());
            return killCountByNpc == null ? 0 : Int(killCountByNpc.Invoke(kills, new[] { sample }));
        }

        private static string Category(object entry, object sample)
        {
            string provider = Read(entry, "UIInfoProvider")?.GetType().Name ?? "";
            if (provider.Contains("TownNPC")) return "town";
            if (provider.Contains("Critter")) return "critter";
            return InfoElement(entry, "BossBestiaryInfoElement") != null ? "boss" : "enemy";
        }

        private static string Text(string key)
        {
            if (languageValue == null) languageValue = lang?.Assembly.GetType("Terraria.Localization.Language")?.GetMethod("GetTextValue", Flags, null, new[] { typeof(string) }, null);
            return languageValue == null ? key : Str(languageValue.Invoke(null, new object[] { key }));
        }

        // The habitats an entry lists on its bestiary page, by display name.
        private static List<string> Habitats(object entry)
        {
            var info = (Read(entry, "Info") as IList)?.Cast<object>() ?? Enumerable.Empty<object>();
            return info.Where(e => e.GetType().GetMethod("GetDisplayNameKey", Flags) != null && !Bool(Read(e, "HideInPortraitInfo")))
                .Select(e => Text(Str(e.GetType().GetMethod("GetDisplayNameKey", Flags).Invoke(e, null)))).Distinct().ToList();
        }

        // Compact rows: [netId, type, frames, unlock, kills, category, name, habitats]; names and
        // habitats of unknown entries are withheld. Habitats index the page's habitat name table.
        private static void SendBestiary(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), page = Math.Max(0, Int(request["page"]));
            if (bestiaryUnsupported || id <= 0) return;
            try
            {
                var entries = BestiaryEntries();
                var samples = NpcSamples();
                var frames = Static("npcFrameCount") as int[];
                var rows = new List<object[]>();
                var habitatNames = new List<string>();
                var habitatIndex = new Dictionary<string, int>();
                int known = 0, total = 0;
                var listed = new List<Tuple<int, object>>();
                foreach (var entry in entries.Cast<object>())
                {
                    var netElement = InfoElement(entry, "NPCNetIdBestiaryInfoElement");
                    if (netElement == null) continue;
                    total++;
                    if (UnlockLevel(entry) > 0) known++;
                    listed.Add(Tuple.Create(Int(Read(netElement, "BestiaryDisplayIndex")), entry));
                }
                listed.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                foreach (var pair in listed.Skip(page * BestiaryPage).Take(BestiaryPage))
                {
                    var entry = pair.Item2;
                    int netId = Int(Read(InfoElement(entry, "NPCNetIdBestiaryInfoElement"), "NetId"));
                    if (samples == null || !samples.TryGetValue(netId, out object sample)) continue;
                    int type = Int(Read(sample, "type")), unlock = UnlockLevel(entry);
                    var places = new List<int>();
                    if (unlock > 0) foreach (var habitat in Habitats(entry))
                    {
                        if (!habitatIndex.TryGetValue(habitat, out int index)) { index = habitatNames.Count; habitatIndex[habitat] = index; habitatNames.Add(habitat); }
                        places.Add(index);
                    }
                    rows.Add(new object[] { netId, type, frames != null && type >= 0 && type < frames.Length ? frames[type] : 1, unlock,
                        unlock > 0 ? KillCount(sample) : 0, Category(entry, sample), unlock > 0 ? Str(Read(sample, "FullName")) : "", places });
                }
                bool more = (page + 1) * BestiaryPage < listed.Count;
                SendPacket(new { version = 1, kind = "bestiary", token, requestId = id, page, more, known, total, entries = rows, habitats = habitatNames });
            }
            catch (Exception ex)
            {
                bestiaryUnsupported = true;
                log("Bestiary disabled: " + (ex.InnerException ?? ex).Message);
            }
        }

        private static void SendBestiaryEntry(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), netId = Int(request["netId"]);
            if (bestiaryUnsupported || id <= 0) return;
            try
            {
                var samples = NpcSamples();
                object sample = null;
                var entry = BestiaryEntries().Cast<object>().FirstOrDefault(e =>
                {
                    var element = InfoElement(e, "NPCNetIdBestiaryInfoElement");
                    return element != null && Int(Read(element, "NetId")) == netId;
                });
                if (entry == null || samples == null || !samples.TryGetValue(netId, out sample)) return;
                int unlock = UnlockLevel(entry);
                if (unlock == 0)
                {
                    SendPacket(new { version = 1, kind = "bestiary_entry", token, requestId = id, netId, unlock });
                    return;
                }
                var info = (Read(entry, "Info") as IList).Cast<object>().ToList();
                var habitats = Habitats(entry);
                object stats = null;
                var statElement = info.FirstOrDefault(e => e.GetType().Name == "NPCStatsReportInfoElement");
                if (statElement != null)
                {
                    statElement.GetType().GetMethod("UpdateBeforeSorting", Flags)?.Invoke(statElement, null);
                    if (!Bool(Read(statElement, "HideStats")))
                        stats = new { life = Int(Read(statElement, "LifeMax")), damage = Int(Read(statElement, "Damage")), defense = Int(Read(statElement, "Defense")),
                            knockback = Convert.ToSingle(Read(statElement, "KnockbackResist")), coins = (long)Convert.ToSingle(Read(statElement, "MonetaryValue")) };
                }
                string flavor = "";
                var flavorElement = info.FirstOrDefault(e => e.GetType().Name == "FlavorTextBestiaryInfoElement");
                if (flavorElement != null && unlock >= 2) flavor = Text(Str(Read(flavorElement, "_key")));
                var drops = new List<object>();
                if (unlock >= 2)
                    foreach (var element in info.Where(e => e.GetType().Name.Contains("ItemDropBestiaryInfoElement") || e.GetType().Name.Contains("ItemFromCatchingNPC")))
                    {
                        var rate = Read(element, "_droprateInfo");
                        if (rate == null)
                        {
                            int caught = Int(Read(element, "_itemType"));
                            if (caught > 0) drops.Add(new { type = caught, name = ItemName(caught), min = 1, max = 1, rate = -1f, caught = true });
                            continue;
                        }
                        var conditions = Read(rate, "conditions") as IList;
                        bool shown = conditions == null || conditions.Cast<object>().All(c =>
                            Bool(c.GetType().GetMethod("CanShowItemDropInUI", Flags, null, Type.EmptyTypes, null)?.Invoke(c, null) ?? true));
                        if (!shown) continue;
                        int type = Int(Read(rate, "itemId"));
                        drops.Add(new { type, name = ItemName(type), min = Int(Read(rate, "stackMin")), max = Int(Read(rate, "stackMax")),
                            rate = unlock >= 4 ? Convert.ToSingle(Read(rate, "dropRate")) : -1f, caught = false });
                        if (drops.Count >= 60) break;
                    }
                SendPacket(new { version = 1, kind = "bestiary_entry", token, requestId = id, netId, unlock,
                    name = Str(Read(sample, "FullName")), kills = KillCount(sample), category = Category(entry, sample),
                    rare = InfoElement(entry, "RareSpawnBestiaryInfoElement") != null, habitats, stats = unlock >= 2 ? stats : null,
                    flavor, drops });
            }
            catch (Exception ex)
            {
                bestiaryUnsupported = true;
                log("Bestiary disabled: " + (ex.InnerException ?? ex).Message);
            }
        }

        private static MethodInfo itemNameValue;
        private static string ItemName(int type)
        {
            if (itemNameValue == null) itemNameValue = lang?.GetMethod("GetItemNameValue", Flags, null, new[] { typeof(int) }, null);
            return itemNameValue == null ? "" : Str(itemNameValue.Invoke(null, new object[] { type }));
        }
    }
}
