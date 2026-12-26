using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
#if LINUX_BRIDGE
using Newtonsoft.Json;
#else
using System.Web.Script.Serialization;
#endif

namespace TerrariaDSVanilla
{
    public static partial class Telemetry
    {
        private static readonly BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
        private static readonly Dictionary<Type, Dictionary<string, MemberInfo>> Members =
            new Dictionary<Type, Dictionary<string, MemberInfo>>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static Action<string> log = _ => { };
#if LINUX_BRIDGE
        private static string Encode(object payload) => JsonConvert.SerializeObject(payload);
        private static Dictionary<string, object> Decode(string payload) =>
            JsonConvert.DeserializeObject<Dictionary<string, object>>(payload, new JsonSerializerSettings { MaxDepth = 8 });
#else
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static string Encode(object payload) => Json.Serialize(payload);
        private static Dictionary<string, object> Decode(string payload) =>
            Json.Deserialize<Dictionary<string, object>>(payload);
#endif
        private static Type main, lang;
        private static MethodInfo buffName;
        private static Socket socket;
        private static IPEndPoint destination;
        private static string token;
        private static long next;
        private static long nextMap;
        private static bool firstMap, mapEnabled, mapUnsupported;
        private static string viewMode = "overview";
        private static int viewX, viewY, viewStep = 2, viewSequence;
        // Preview grid shaped like the panel's map box; detail is four times finer.
        private static int viewCols = MapWidth, viewRows = MapHeight;
        private static MapJob mapJob;
        private static MapFrame mapFrame;
        private static bool viewActive, binaryPatches;
        private static byte[] patchPacket;
        private static int patchHeaderSize;
        private static int generation, mapPlayerX, mapPlayerY;
        private static long nextItems, nextFullItems, nextProfile;
        private static bool profile;
        private static long stateTicks, mapTicks, stateCalls, mapCalls, reusedPatches, sampledPatches;
        private static readonly SlotSnapshot Inventory = new SlotSnapshot();
        private static readonly SlotSnapshot Misc = new SlotSnapshot(), MiscDyes = new SlotSnapshot();
        private static readonly SlotSnapshot Equipment = new SlotSnapshot();
        private static readonly SlotSnapshot Dyes = new SlotSnapshot();
        private static readonly SlotSnapshot Trash = new SlotSnapshot();
        private static readonly SlotSnapshot Container = new SlotSnapshot();
        private static int shownChest = -1;
        private static readonly Dictionary<int, string> BuffNames = new Dictionary<int, string>();
        private static readonly byte[] RequestBuffer = new byte[1024];
        private const int MapWidth = 120, MapHeight = 100, PatchSize = 32;
        private sealed class MapFrame
        {
            public object Map;
            public int Width, Height, DetailW, DetailH, Step, Left, Top, SpanX, SpanY, WorldWidth, WorldHeight, Sequence, Generation;
            public string Mode;
            public bool PreviewSent;
            public int PatchIndex;
            public List<int> Patches;
            public long RefreshAt, Started, FullRefreshAt;
            public bool Refreshing, ForceSend = true;
            public byte[][] LastPatches;
            public long[] SampledAt;
            public int[] PreviewXs, PreviewYs, DetailXs, DetailYs;
            public int[] Queue;
            public int QueueIndex;
        }
        private sealed class MapJob
        {
            public MapFrame Frame;
            public int Width, Height, X, Y, Index;
            public bool Preview, Reused;
            public byte[] Pixels;
        }
        private static Func<object, int, int, int> mapPixel;
        private static Type mapHelper;
        private static bool first;

        internal static bool Configure()
        {
            token = Environment.GetEnvironmentVariable("TERRARIADS_TOKEN");
            int port;
            if (string.IsNullOrEmpty(token) || token.Length < 16 || token.Length > 128 ||
                !int.TryParse(Environment.GetEnvironmentVariable("TERRARIADS_PORT"), out port) ||
                port < 1024 || port > 65535)
            {
                if (!ConfigureLink()) return false;
            }
            else destination = new IPEndPoint(IPAddress.Loopback, port);
            byte[] session = System.Text.Encoding.UTF8.GetBytes(token);
            patchHeaderSize = 4 + session.Length + 7 * sizeof(int);
            patchPacket = new byte[patchHeaderSize + PatchSize * PatchSize * 3];
            patchPacket[0] = (byte)'T'; patchPacket[1] = (byte)'D';
            patchPacket[2] = (byte)'P'; patchPacket[3] = 1;
            Buffer.BlockCopy(session, 0, patchPacket, 4, session.Length);
            mapEnabled = Environment.GetEnvironmentVariable("TERRARIADS_MAP") != "0";
            profile = Environment.GetEnvironmentVariable("TERRARIADS_PROFILE") == "1";
            hotbarRequested = Environment.GetEnvironmentVariable("TERRARIADS_HOTBAR") == "1";
            inventoryRequested = Environment.GetEnvironmentVariable("TERRARIADS_INVENTORY") == "1";
            hudRequested = ParseHud(Environment.GetEnvironmentVariable("TERRARIADS_HIDE_HUD"));
            return true;
        }

        internal static void Bind(Assembly game, Type type, Action<string> logger)
        {
            log = logger;
            main = type;
            lang = game.GetType("Terraria.Lang");
            mapHelper = game.GetType("Terraria.Map.MapHelper");
            ConfigureHotbar(game);
            ConfigureInventory(game);
            ConfigureHud(game);
            ConfigureInfo(game);
            ConfigureChat(game);
            if (lang != null) buffName = lang.GetMethod("GetBuffName", Flags, null, new[] { typeof(int) }, null);
        }

        internal static object Read(Type type, object target, string name)
        {
            var member = Member(type, name);
            var field = member as FieldInfo;
            if (field != null) return field.GetValue(target);
            var prop = member as PropertyInfo;
            return prop == null ? null : prop.GetValue(target, null);
        }

        private static MemberInfo Member(Type type, string name)
        {
            MemberInfo member;
            lock (Members)
            {
                Dictionary<string, MemberInfo> fields;
                if (!Members.TryGetValue(type, out fields))
                {
                    fields = new Dictionary<string, MemberInfo>(StringComparer.Ordinal);
                    Members[type] = fields;
                }
                if (!fields.TryGetValue(name, out member))
                {
                    member = (MemberInfo)type.GetField(name, Flags) ?? type.GetProperty(name, Flags);
                    fields[name] = member;
                }
            }
            return member;
        }
        private static object Read(object target, string name) =>
            target == null ? null : Read(target.GetType(), target, name);
        private static int Int(object value) { try { return Convert.ToInt32(value); } catch { return 0; } }
        private static bool Bool(object value) => value is bool && (bool)value;
        private static string Str(object value) => value == null ? "" : value.ToString();
        private static object Static(string name) => Read(main, null, name);
        private static int AnimationFrames(Array animations, int type)
        {
            if (animations == null || type >= animations.Length) return 1;
            var animation = animations.GetValue(type);
            return animation != null && animation.GetType().Name == "DrawAnimationVertical"
                ? Math.Max(1, Int(Read(animation, "FrameCount"))) : 1;
        }

        private sealed class SlotSnapshot
        {
            private struct Slot
            {
                public int Type, Stack, Rare, Category;
                public string Name, Use;
                public bool Favorite, Equip;

                public bool Matches(Slot other) => Type == other.Type && Stack == other.Stack &&
                    Rare == other.Rare && Name == other.Name && Favorite == other.Favorite;
            }

            private Slot[] slots = new Slot[0];

            public void Reset() { slots = new Slot[0]; }

            public void Write(Dictionary<string, object> payload, string key, Array items, Array animations, bool full,
                Func<object, bool> equippable = null, int limit = int.MaxValue, Func<object, string> usable = null)
            {
                int count = Math.Max(0, Math.Min(limit, items?.Length ?? 0));
                bool changed = slots.Length != count;
                if (changed) slots = new Slot[count];
                for (int i = 0; i < count; i++)
                {
                    var item = items.GetValue(i);
                    int type = Int(Read(item, "type")), stack = Int(Read(item, "stack"));
                    var slot = type <= 0 || stack <= 0 ? default(Slot) : new Slot {
                        Type = type, Stack = stack, Name = Str(Read(item, "Name")),
                        Rare = Int(Read(item, "rare")), Favorite = Bool(Read(item, "favorited"))
                    };
                    if (slot.Type > 0 && equippable != null)
                        slot.Equip = slot.Type == slots[i].Type ? slots[i].Equip : equippable(item);
                    if (slot.Type > 0) slot.Category = slot.Type == slots[i].Type ? slots[i].Category : ItemCategory(item);
                    // What the item window's Use button does, for the drag-to-bottom-edge gesture.
                    if (slot.Type > 0 && usable != null && i < CursorSlot)
                        slot.Use = slot.Type == slots[i].Type ? slots[i].Use : usable(item);
                    if (!slot.Matches(slots[i])) changed = true;
                    slots[i] = slot;
                }
                if (!full && !changed) return;
                var result = new List<object>(count);
                for (int i = 0; i < count; i++)
                {
                    var item = slots[i];
                    if (item.Type > 0) result.Add(new { slot = i, type = item.Type, stack = item.Stack,
                        name = item.Name, rare = item.Rare, favorite = item.Favorite, equip = item.Equip, use = item.Use ?? "", category = item.Category,
                        frames = AnimationFrames(animations, item.Type) });
                }
                payload[key] = result;
            }
        }

        private sealed class Buff { public int type; public string name; public int index; public bool removable; public int time; }

        private static List<Buff> Buffs(object player)
        {
            var active = Read(player, "buffType") as int[];
            var result = new List<Buff>();
            if (active == null) return result;
            var debuff = Static("debuff") as bool[];
            var times = Read(player, "buffTime") as int[];
            for (int index = 0; index < active.Length; index++)
            {
                int id = active[index];
                if (id <= 0) continue;
                if (!BuffNames.TryGetValue(id, out string name))
                {
                    name = buffName == null ? "Buff " + id : Str(buffName.Invoke(null, new object[] { id }));
                    BuffNames[id] = name;
                }
                // The game's right-click removal refuses debuffs and two special buffs.
                bool removable = removeBuff != null && (debuff == null || id >= debuff.Length || !debuff[id]) && id != 60 && id != 151;
                result.Add(new Buff { type = id, name = name, index = index, removable = removable,
                    time = times != null && index < times.Length ? times[index] / 60 : 0 });
            }
            return result;
        }

        // Resolve the game's own explored-map accessor and color converter once.
        // Compiled expressions avoid boxing and reflection per tile.
        // Stable per-world key for panel-side waypoints. Falls back to the numeric world id.
        private static string WorldId()
        {
            var id = Read(Static("ActiveWorldFileData"), "UniqueId");
            if (id is Guid guid && guid != Guid.Empty) return guid.ToString();
            return "id-" + Int(Static("worldID"));
        }

        private static Func<object, int, int, int> MakeMapReader(Type worldMapType)
        {
            var indexer = worldMapType.GetProperties(Flags).FirstOrDefault(p =>
            {
                var indices = p.GetIndexParameters();
                return indices.Length == 2 && indices.All(i => i.ParameterType == typeof(int))
                    && p.PropertyType.Name == "MapTile" && p.GetGetMethod(true) != null;
            });
            if (indexer == null) throw new MissingMemberException("WorldMap[int,int]");
            var tileType = indexer.PropertyType;
            var map = Expression.Parameter(typeof(object), "map");
            var x = Expression.Parameter(typeof(int), "x");
            var y = Expression.Parameter(typeof(int), "y");
            var tile = Expression.Variable(tileType, "tile");
            var light = Expression.Convert(Expression.PropertyOrField(tile, "Light"), typeof(int));
            var knownTypes = new[] { mapHelper, tileType, worldMapType }.Where(t => t != null);
            // New releases may move the color helpers to another map type.
            Type[] assemblyTypes;
            try { assemblyTypes = tileType.Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { assemblyTypes = ex.Types; }
            var types = knownTypes.Concat(assemblyTypes.Where(t => t != null &&
                t.Namespace == "Terraria.Map" &&
                (t.Name.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 t.Name.IndexOf("helper", StringComparison.OrdinalIgnoreCase) >= 0))).Distinct().ToArray();
            Expression getColor = null;
            bool approximate = false;
            foreach (var type in types)
            {
                foreach (var method in type.GetMethods(Flags))
                {
                    if (!new[] { "GetMapTileXnaColor", "GetMapTileColor", "GetTileColor", "GetColor" }.Contains(method.Name))
                        continue;
                    if (!HasRgb(method.ReturnType)) continue;
                    var ps = method.GetParameters();
                    if (!method.IsStatic && type == tileType && ps.Length == 0)
                    {
                        getColor = Expression.Call(tile, method);
                    }
                    else if (method.IsStatic && ps.Length >= 1 &&
                        (ps[0].ParameterType == tileType || ps[0].ParameterType == tileType.MakeByRefType()))
                    {
                        if (ps.Length == 1) getColor = Expression.Call(method, tile);
                        else if (ps.Length == 3 && ps.Skip(1).All(p => p.ParameterType == typeof(int)))
                            getColor = Expression.Call(method, tile, x, y);
                    }
                    if (getColor != null)
                    {
                        log("Map color accessor: " + type.FullName + "." + method);
                        break;
                    }
                }
                if (getColor != null) break;
            }
            // Some vanilla releases expose only the map's internal palette.
            // Read the installed game's palette by tile type; approximate light, no paint.
            if (getColor == null)
            {
                foreach (var type in types)
                {
                    var palette = type.GetFields(Flags).FirstOrDefault(f =>
                        f.IsStatic && f.FieldType.IsArray && f.FieldType.GetArrayRank() == 1 &&
                        HasRgb(f.FieldType.GetElementType()) &&
                        (f.Name.IndexOf("colorLookup", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         f.Name.IndexOf("palette", StringComparison.OrdinalIgnoreCase) >= 0));
                    if (palette == null) continue;
                    var array = Expression.Field(null, palette);
                    var index = Expression.Convert(Expression.PropertyOrField(tile, "Type"), typeof(int));
                    var valid = Expression.AndAlso(Expression.NotEqual(array, Expression.Constant(null, palette.FieldType)),
                        Expression.AndAlso(Expression.GreaterThanOrEqual(index, Expression.Constant(0)),
                            Expression.LessThan(index, Expression.ArrayLength(array))));
                    getColor = Expression.Condition(valid, Expression.ArrayIndex(array, index),
                        Expression.Default(palette.FieldType.GetElementType()));
                    approximate = true;
                    log("Map color accessor: " + type.FullName + "." + palette.Name +
                        " (palette fallback; paint not reproduced)");
                    break;
                }
            }
            if (getColor == null)
            {
                // Capture signatures once to make a later version-specific fix possible.
                foreach (var type in types)
                {
                    log("Map type: " + type.FullName);
                    foreach (var m in type.GetMethods(Flags).Where(m => m.Name.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0))
                        log("Map method: " + m);
                    foreach (var f in type.GetFields(Flags).Where(f => f.Name.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0))
                        log("Map field: " + f);
                }
                throw new MissingMethodException("No supported map color accessor or palette");
            }
            var color = Expression.Variable(getColor.Type, "color");
            Func<string, Expression> channel = name =>
            {
                Expression value = Expression.Convert(Expression.PropertyOrField(color, name), typeof(int));
                return approximate ? Expression.Divide(Expression.Multiply(value, light), Expression.Constant(255)) : value;
            };
            var rgb = Expression.Or(Expression.Or(
                Expression.LeftShift(channel("R"), Expression.Constant(16)),
                Expression.LeftShift(channel("G"), Expression.Constant(8))), channel("B"));
            var body = Expression.Block(new[] { tile, color },
                Expression.Assign(tile, Expression.Call(Expression.Convert(map, worldMapType),
                    indexer.GetGetMethod(true), x, y)),
                Expression.Condition(Expression.Equal(light, Expression.Constant(0)),
                    Expression.Constant(0),
                    Expression.Block(Expression.Assign(color, getColor), rgb)));
            return Expression.Lambda<Func<object, int, int, int>>(body, map, x, y).Compile();
        }

        private static bool HasRgb(Type type)
        {
            if (type == null || !type.IsValueType) return false;
            return new[] { "R", "G", "B" }.All(n =>
                type.GetField(n, Flags) != null || type.GetProperty(n, Flags) != null);
        }

        // A game-free contract test verifies the by-ref color conversion and fog-of-war.
        public struct MapTile { public byte Light; public int Type; }
        public struct TestColor { public byte R, G, B; }
        public sealed class TestMap
        {
            public MapTile this[int x, int y] =>
                new MapTile { Light = (byte)(x == 0 ? 0 : 255), Type = y };
        }
        public static class TestMapHelper
        {
            public static TestColor GetMapTileXnaColor(ref MapTile tile) =>
                new TestColor { R = 0x12, G = (byte)tile.Type, B = 0x56 };
        }
        public static class TestCoordinateHelper
        {
            public static TestColor GetMapTileColor(MapTile tile, int x, int y) =>
                new TestColor { R = (byte)x, G = (byte)y, B = 0x56 };
        }
        public static class TestPaletteHelper
        {
            public static TestColor[] colorLookup = new[] { new TestColor { R = 0x12, G = 0x34, B = 0x56 } };
        }
        internal static int MapSelfTest()
        {
            mapHelper = typeof(TestMapHelper);
            var reader = MakeMapReader(typeof(TestMap));
            if (reader(new TestMap(), 0, 0x34) != 0) return 1;
            if (reader(new TestMap(), 1, 0x34) != 0x123456) return 2;
            mapHelper = typeof(TestCoordinateHelper);
            reader = MakeMapReader(typeof(TestMap));
            if (reader(new TestMap(), 0, 0x34) != 0 || reader(new TestMap(), 0x12, 0x34) != 0x123456) return 3;
            mapHelper = typeof(TestPaletteHelper);
            reader = MakeMapReader(typeof(TestMap));
            if (reader(new TestMap(), 0, 0) != 0 || reader(new TestMap(), 1, 0) != 0x123456 ||
                reader(new TestMap(), 1, 1) != 0) return 4;
            if (!EqualPixels(new byte[]{1,2,3},new byte[]{1,2,3}) ||
                EqualPixels(new byte[]{1,2,3},new byte[]{1,2,4})) return 5;
            // Completed frame: near-player refresh must not request another preview.
            viewActive = true; mapPlayerX = mapPlayerY = 48;
            mapFrame = new MapFrame { DetailW=96, DetailH=96, SpanX=96, SpanY=96,
                PreviewSent=true, Mode="follow", Patches=Enumerable.Range(0,9).ToList(),
                Queue=Enumerable.Range(0,9).ToArray(), QueueIndex=9,
                RefreshAt=100, FullRefreshAt=30000 };
            ScheduleMapJob(100);
            if (mapJob == null || mapJob.Preview || mapFrame.ForceSend || mapFrame.Queue.Length != 9) return 6;
            ResetMapView();
            if (AlignOrigin(47,1000,192,192)!=32 || AlignOrigin(1000,1000,192,192)!=992 ||
                SampleCoordinates(10,4,2)[1]!=13) return 7;
            var oldFrame=new MapFrame { Map=new object(), Left=0, Top=0, SpanX=192, SpanY=128, DetailW=192, DetailH=128,
                Patches=Enumerable.Range(0,24).ToList(), LastPatches=new byte[24][], SampledAt=new long[24] };
            for(int i=0;i<24;i++) { oldFrame.LastPatches[i]=new byte[]{(byte)i}; oldFrame.SampledAt[i]=1000; }
            var newFrame=new MapFrame { Map=oldFrame.Map, Left=32, Top=0, SpanX=192, SpanY=128, DetailW=192, DetailH=128,
                Patches=Enumerable.Range(0,24).ToList(), LastPatches=new byte[24][], SampledAt=new long[24] };
            if(ReusePatches(oldFrame,newFrame,2000,160,64)==0 || newFrame.LastPatches[0]!=oldFrame.LastPatches[1] ||
                newFrame.LastPatches[10]!=null || newFrame.LastPatches[5]!=null || newFrame.SampledAt[0]!=1000) return 8;
            newFrame.LastPatches=new byte[24][];
            if(ReusePatches(oldFrame,newFrame,17000,160,64)!=0) return 9;
            return 0;
        }

        private static string[] TooltipLines(object item)
        {
            var tooltip = Read(item, "ToolTip");
            if (tooltip == null) return new string[0];
            var getLine = tooltip.GetType().GetMethod("GetLine", Flags, null, new[] { typeof(int) }, null);
            if (getLine == null) return new string[0];
            int count = Math.Min(30, Int(Read(tooltip, "Lines")));
            var lines = new List<string>(Math.Max(0, count));
            for (int i = 0; i < count; i++)
            {
                string line = Str(getLine.Invoke(tooltip, new object[] { i }));
                if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);
            }
            return lines.ToArray();
        }

        // The game's tooltip builder, used for the reforge lines (+x% damage …), which it
        // works out against an unmodified copy of the item and colours good or bad.
        private static MethodInfo tooltipLines;
        private static bool tooltipLinesResolved;

        private static object[] PrefixLines(object item)
        {
            if (Int(Read(item, "prefix")) <= 0) return new object[0];
            if (!tooltipLinesResolved)
            {
                tooltipLinesResolved = true;
                tooltipLines = main.GetMethods(Flags).FirstOrDefault(m => m.Name == "MouseText_DrawItemTooltip_GetLinesInfo" &&
                    m.IsStatic && m.GetParameters().Length == 6 && m.GetParameters()[4].ParameterType == typeof(string[]));
            }
            if (tooltipLines == null || cloneItem == null) return new object[0];
            var parameters = tooltipLines.GetParameters();
            var colorType = parameters[5].ParameterType.GetElementType();
            var copy = cloneItem.Invoke(item, null);
            // Not hovering a loadout-shared slot, so no loadout lines.
            var context = copy.GetType().GetField("tooltipContext", Flags);
            if (context != null && context.FieldType == typeof(int)) context.SetValue(copy, -1);
            var text = new string[30];
            var colors = Array.CreateInstance(colorType, 30);
            var args = new object[] { copy, 0, Convert.ToSingle(Read(item, "knockBack")), 1, text, colors };
            try { tooltipLines.Invoke(null, args); }
            catch (TargetInvocationException ex) { log("Reforge lines disabled: " + ex.InnerException?.Message); tooltipLines = null; return new object[0]; }
            int count = Math.Min(30, Int(args[3]));
            var result = new List<object>();
            for (int i = 1; i < count; i++)
            {
                if (string.IsNullOrWhiteSpace(text[i])) continue;
                var color = colors.GetValue(i);
                int r = Int(Read(color, "R")), g = Int(Read(color, "G")), b = Int(Read(color, "B"));
                // The two colours the game uses only for reforge comparisons.
                if (r == 120 && g == 190 && b == 120) result.Add(new { text = text[i], good = true });
                else if (r == 190 && g == 120 && b == 120) result.Add(new { text = text[i], good = false });
            }
            return result.ToArray();
        }

        // What an item is and does, before player bonuses, for the item window and the crafting page.
        private static object ItemStats(object item)
        {
            string style = Bool(Read(item, "melee")) ? "melee" : Bool(Read(item, "ranged")) ? "ranged" : Bool(Read(item, "magic")) ? "magic"
                : Bool(Read(item, "summon")) ? "summon" : "";
            string worn = Int(Read(item, "headSlot")) >= 0 ? "head" : Int(Read(item, "bodySlot")) >= 0 ? "body"
                : Int(Read(item, "legSlot")) >= 0 ? "legs" : Bool(Read(item, "accessory")) ? "accessory" : "";
            return new { damage = Int(Read(item, "damage")), style, crit = Int(Read(item, "crit")), useTime = Int(Read(item, "useAnimation")),
                knockback = Convert.ToSingle(Read(item, "knockBack")), defense = Int(Read(item, "defense")), mana = Int(Read(item, "mana")),
                healLife = Int(Read(item, "healLife")), healMana = Int(Read(item, "healMana")), pick = Int(Read(item, "pick")),
                axe = Int(Read(item, "axe")) * 5, hammer = Int(Read(item, "hammer")), fishing = Int(Read(item, "fishingPole")), bait = Int(Read(item, "bait")),
                worn, vanity = Bool(Read(item, "vanity")), ammo = Int(Read(item, "ammo")) > 0, places = Int(Read(item, "createTile")) >= 0 || Int(Read(item, "createWall")) > 0,
                buff = Int(Read(item, "buffType")) > 0 && buffName != null ? Str(buffName.Invoke(null, new object[] { Int(Read(item, "buffType")) })) : "",
                buffSeconds = Int(Read(item, "buffTime")) / 60, material = Bool(Read(item, "material")), consumable = Bool(Read(item, "consumable")),
                value = Int(Read(item, "value")) };
        }

        private static void SendItemDetails(object player, Dictionary<string, object> request)
        {
            string container = Str(request["container"]);
            if (container != "inventory" && container != "armor" && container != "dye" && container != "chest" &&
                container != "shop" && container != "miscEquips" && container != "miscDyes") return;
            int id = Int(request["requestId"]), index = Int(request["slot"]), type = Int(request["type"]);
            string name = Str(request["name"]);
            var slots = container == "chest" ? ContainerItems(player, out _)
                : container == "shop" ? ShopItems(Int(Static("npcShop")))
                : Read(player, container) as Array;
            if (id <= 0 || type <= 0 || slots == null || index < 0 || index >= slots.Length) return;
            var item = slots.GetValue(index);
            if (Int(Read(item, "type")) != type || Str(Read(item, "Name")) != name || Int(Read(item, "stack")) <= 0)
            {
                SendPacket(new { version = 1, kind = "item_details", token, requestId = id, changed = true });
                return;
            }

            // These are intrinsic item values, before player bonuses.
            string[] lines;
            try { lines = TooltipLines(item); }
            catch (Exception ex) when (ex is TargetInvocationException || ex is AmbiguousMatchException)
            {
                lines = new string[0];
            }
            object[] prefix;
            // The details must still arrive if the reforge lines cannot be read.
            try { prefix = PrefixLines(item); }
            catch (Exception ex)
            {
                if (tooltipLines != null) log("Reforge lines disabled: " + ex.Message);
                tooltipLines = null;
                prefix = new object[0];
            }
            SendPacket(new { version = 1, kind = "item_details", token, requestId = id, lines, prefix,
                stats = ItemStats(item),
                damage = Int(Read(item, "damage")), defense = Int(Read(item, "defense")),
                mana = Int(Read(item, "mana")),
                healLife = Int(Read(item, "healLife")), healMana = Int(Read(item, "healMana")),
                pick = Int(Read(item, "pick")), axe = Int(Read(item, "axe")) * 5, hammer = Int(Read(item, "hammer")),
                accessory = Bool(Read(item, "accessory")), material = Bool(Read(item, "material")),
                consumable = Bool(Read(item, "consumable")),
                useKind = container == "inventory" && index < CursorSlot ? UseKind(item) ?? "" : "" });
        }

        private static bool hotbarRequested;
        private static FieldInfo hotbarState;
        private static MethodInfo selectHotbar;

        private static void ConfigureHotbar(Assembly game)
        {
            if (!hotbarRequested) return;
            var playerType = game.GetType("Terraria.Player");
            var state = playerType?.GetField("selectedItemState", Flags);
            var select = state?.FieldType.GetMethod("Select", Flags, null, new[] { typeof(int) }, null);
            if (state == null || state.IsStatic || state.IsInitOnly || select == null || select.IsStatic ||
                state.FieldType.GetProperty("CanChangeSelectedItemImmediately", Flags) == null ||
                state.FieldType.GetProperty("HasActiveOverride", Flags) == null) return;
            hotbarState = state;
            selectHotbar = select;
        }

        private static void SelectHotbar(object player, Dictionary<string, object> request)
        {
            if (selectHotbar == null || !request.TryGetValue("slot", out object value) ||
                !(value is int || value is long)) return;
            long slot = Convert.ToInt64(value);
            int id = Int(request["requestId"]);
            if (slot < 0 || slot > 9 || id <= 0) return;
            var state = hotbarState.GetValue(player);
            if (state == null) return;

            bool allowed = !Bool(Read(player, "dead")) && !Bool(Read(state, "HasActiveOverride")) &&
                Bool(Read(state, "CanChangeSelectedItemImmediately"));
            if (allowed)
            {
                selectHotbar.Invoke(state, new object[] { (int)slot });
                // Terraria's selection state is a struct. Reflection invokes on a
                // boxed copy, so store the result back on the same live player.
                if (hotbarState.FieldType.IsValueType) hotbarState.SetValue(player, state);
            }
            SendPacket(new { version = 1, kind = "hotbar_result", token, requestId = id,
                selected = Int(Read(player, "selectedItem")), requested = (int)slot, allowed });
        }

        private static bool inventoryRequested;
        private static MethodInfo turnToAir, fitsAmmoSlot, findRecipes;
        private static PropertyInfo isACoin;
        private static Action<object, int> setStack;
        private const int CoinSlots = 50, AmmoSlots = 54, CursorSlot = 58, TrashSlot = 59;
        private static FieldInfo trashField;

        private static object[] DefaultArguments(MethodInfo method) =>
            method.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : Type.Missing).ToArray();

        private static void ConfigureInventory(Assembly game)
        {
            if (!inventoryRequested) return;
            var itemType = game.GetType("Terraria.Item");
            if (itemType == null) { log("Inventory control unavailable: Terraria.Item not found"); return; }
            var air = itemType.GetMethods(Flags).FirstOrDefault(m => m.Name == "TurnToAir" && !m.IsStatic &&
                m.GetParameters().All(p => p.IsOptional));
            var ammo = itemType.GetMethod("FitsAmmoSlot", Flags, null, Type.EmptyTypes, null);
            var coin = itemType.GetProperty("IsACoin", Flags);
            var stack = Member(itemType, "stack");
            var stackField = stack as FieldInfo;
            var stackProperty = stack as PropertyInfo;
            Action<object, int> setter = null;
            if (stackField != null && !stackField.IsStatic && !stackField.IsInitOnly && stackField.FieldType == typeof(int))
                setter = (item, value) => stackField.SetValue(item, value);
            else if (stackProperty != null && stackProperty.PropertyType == typeof(int) && stackProperty.GetSetMethod(true) != null)
                setter = (item, value) => stackProperty.SetValue(item, value, null);
            if (air == null || ammo == null || ammo.IsStatic || ammo.ReturnType != typeof(bool) ||
                coin == null || coin.PropertyType != typeof(bool) || coin.GetGetMethod(true) == null ||
                setter == null || Member(itemType, "maxStack") == null)
            {
                log("Inventory control unavailable: this Terraria build lacks the expected item slot rules");
                return;
            }
            // Optional: older releases refresh the crafting list through this routine.
            findRecipes = game.GetType("Terraria.Recipe")?.GetMethods(Flags).FirstOrDefault(m =>
                m.Name == "FindRecipes" && m.IsStatic && m.GetParameters().All(p => p.IsOptional));
            turnToAir = air; fitsAmmoSlot = ammo; isACoin = coin; setStack = setter;
            // The trash can is a separate player field; the panel shows it as virtual slot 59.
            var trash = game.GetType("Terraria.Player")?.GetField("trashItem", Flags);
            if (trash != null && !trash.IsStatic && !trash.IsInitOnly && trash.FieldType == itemType) trashField = trash;
            else log("Trash control unavailable: Player.trashItem not found");
            log("Inventory control enabled" + (findRecipes == null ? " (no recipe refresh routine found)" : ""));
            ConfigureEquipment(game, itemType);
            ConfigureItemActions(game, itemType);
        }

        // Item window actions, each through the game's own routine where one exists.
        private static MethodInfo sortInventory, sortChest, dropItem, cloneItem, quickHeal, quickMana,
            healPick, manaPick, buffCheck, buffUse, countBuffs, playSound, pendingActions;
        private static FieldInfo favoritedField;
        private static MethodInfo openContainer, quickStackAll;
        private static bool[] openableBag;
        private static readonly List<string> itemActions = new List<string>();
        // Permanent upgrades (Life Crystal, Mana Crystal …) by item type: the game's own
        // ItemCheck_Use* routine that applies each one during an item swing.
        private static readonly Dictionary<int, MethodInfo> upgradeUses = new Dictionary<int, MethodInfo>();
        private static FieldInfo itemAnimationField, itemTimeField, itemTimeMaxField;

        private static void ConfigureItemActions(Assembly game, Type itemType)
        {
            var sorting = game.GetType("Terraria.UI.ItemSorting");
            var playerType = game.GetType("Terraria.Player");
            if (playerType == null) return;
            MethodInfo Find(Type type, string name, params Type[] args) =>
                type?.GetMethod(name, Flags, null, args, null);
            sortInventory = Find(sorting, "SortInventory");
            sortChest = Find(sorting, "SortChest");
            if (sortInventory != null && sortInventory.IsStatic) itemActions.Add("sort");
            if (sortChest != null && sortChest.IsStatic && chestControl) itemActions.Add("chest_sort");
            // The inventory's "Quick stack to nearby chests" button.
            quickStackAll = Find(playerType, "QuickStackAllChests");
            if (quickStackAll != null && !quickStackAll.IsStatic) itemActions.Add("stack_nearby");
            var favorited = itemType.GetField("favorited", Flags);
            if (favorited != null && favorited.FieldType == typeof(bool) && !favorited.IsStatic)
            {
                favoritedField = favorited;
                itemActions.Add("favorite");
            }
            dropItem = Find(playerType, "DropSelectedItem", typeof(int), itemType.MakeByRefType());
            if (dropItem != null) itemActions.Add("drop");
            cloneItem = Find(itemType, "Clone");
            if (cloneItem != null && cloneItem.ReturnType == itemType) itemActions.Add("split");
            pendingActions = Find(main, "LocalPlayerHasPendingInventoryActions");
            quickHeal = Find(playerType, "QuickHeal"); healPick = Find(playerType, "QuickHeal_GetItemToUse");
            quickMana = Find(playerType, "QuickMana"); manaPick = Find(playerType, "QuickMana_GetItemToUse");
            buffCheck = Find(playerType, "QuickBuff_ShouldUseItem", itemType, typeof(int).MakeByRefType());
            buffUse = Find(playerType, "QuickBuff_UseItemForBuff", itemType, typeof(int));
            countBuffs = Find(playerType, "CountBuffs");
            var soundStyle = Member(itemType, "UseSound");
            var styleType = (soundStyle as FieldInfo)?.FieldType ?? (soundStyle as PropertyInfo)?.PropertyType;
            playSound = game.GetType("Terraria.Audio.SoundEngine")?.GetMethods(Flags).FirstOrDefault(m =>
                m.Name == "PlaySound" && m.IsStatic && m.GetParameters().Length >= 2 &&
                m.GetParameters()[0].ParameterType == styleType &&
                m.GetParameters()[1].ParameterType.Name == "Vector2" &&
                m.GetParameters().Skip(2).All(p => p.IsOptional));
            // The game's right-click on bags, crates and presents.
            var slotType = game.GetType("Terraria.UI.ItemSlot");
            var playerArg = playerType;
            openContainer = Find(slotType, "TryOpenContainer", itemType.MakeArrayType(), typeof(int), typeof(int), playerArg);
            openableBag = game.GetType("Terraria.ID.ItemID+Sets")?.GetField("OpenableBag", Flags)?.GetValue(null) as bool[];
            if (openContainer == null || !openContainer.IsStatic) openableBag = null;
            itemAnimationField = playerType.GetField("itemAnimation", Flags);
            itemTimeField = playerType.GetField("itemTime", Flags);
            itemTimeMaxField = playerType.GetField("itemTimeMax", Flags);
            if (itemAnimationField?.FieldType == typeof(int) && itemTimeField?.FieldType == typeof(int) &&
                itemTimeMaxField?.FieldType == typeof(int))
            {
                var routines = new (string name, int[] types)[] {
                    ("ItemCheck_UseLifeCrystal", new[] { 29 }), ("ItemCheck_UseManaCrystal", new[] { 109 }),
                    ("ItemCheck_UseLifeFruit", new[] { 1291 }), ("ItemCheck_UseDemonHeart", new[] { 3335 }),
                    ("ItemCheck_UseTorchGodsFavor", new[] { 5043 }), ("ItemCheck_UseArtisanLoaf", new[] { 5326 }),
                    ("ItemCheck_UseCombatBook", new[] { 4382, 5336 }), ("ItemCheck_UsePeddlersSatchel", new[] { 5343 }),
                    ("ItemCheck_UseShimmerPermanentItems", new[] { 5337, 5338, 5339, 5340, 5341, 5342 }) };
                foreach (var (name, types) in routines)
                {
                    var routine = Find(playerType, name, itemType);
                    if (routine != null && !routine.IsStatic) foreach (int type in types) upgradeUses[type] = routine;
                }
            }
            if (pendingActions != null && quickHeal != null && healPick != null && quickMana != null && manaPick != null &&
                buffCheck != null && buffUse != null && countBuffs != null) itemActions.Add("use");
            log("Item actions: " + string.Join(", ", itemActions));
        }

        // What the panel's Use button would do with this item, or null.
        private static string UseKind(object item)
        {
            if (!itemActions.Contains("use") || IsAir(item)) return null;
            int type = Int(Read(item, "type"));
            if (openableBag != null && type < openableBag.Length && openableBag[type]) return "open";
            if (upgradeUses.ContainsKey(type) && turnToAir != null && setStack != null) return "upgrade";
            if (Bool(Read(item, "potion")) && Int(Read(item, "healLife")) > 0) return "heal";
            if (Int(Read(item, "healMana")) > 0) return "mana";
            if (Int(Read(item, "buffType")) > 0 && !Bool(Read(item, "summon"))) return "buff";
            return null;
        }

        private static void ItemAction(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            string action = Str(request["action"]);
            if (id <= 0 || !itemActions.Contains(action)) return;
            var inventory = Read(player, "inventory") as Array;
            string reason = InventoryBusy(player, inventory);
            if (reason == null && action == "sort")
            {
                sortInventory.Invoke(null, null);
                InventoryResult(id, action, null);
                return;
            }
            if (reason == null && action == "stack_nearby")
            {
                if (Bool(pendingActions?.Invoke(null, null))) reason = "busy";
                else { quickStackAll.Invoke(player, null); PlaySoundId(12); }
                InventoryResult(id, action, reason);
                return;
            }
            if (reason == null && action == "chest_sort")
            {
                reason = ChestCheck(player, request, out _, out _);
                if (reason == null) sortChest.Invoke(null, null);
                InventoryResult(id, action, reason);
                return;
            }
            int slot = Int(request["slot"]);
            object item = null;
            if (reason == null && (slot < 0 || slot >= CursorSlot)) reason = "slot";
            if (reason == null)
            {
                item = inventory.GetValue(slot);
                if (IsAir(item) || Int(Read(item, "type")) != Int(request["type"])) reason = "changed";
            }
            if (reason == null)
            {
                if (action == "favorite") favoritedField.SetValue(item, !Bool(favoritedField.GetValue(item)));
                else if (action == "drop") reason = DropItem(player, inventory, slot, item);
                else if (action == "split") reason = SplitItem(inventory, slot, item);
                else reason = UseItem(player, inventory, slot, item);
            }
            InventoryResult(id, action, reason);
        }

        private static string DropItem(object player, Array inventory, int slot, object item)
        {
            if (Bool(favoritedField?.GetValue(item))) return "favorite";
            // The game's throw routine; it hands back the emptied slot through the ref argument.
            var args = new object[] { slot, item };
            dropItem.Invoke(player, args);
            inventory.SetValue(args[1], slot);
            return null;
        }

        // Half the stack goes to the first empty backpack slot, then the hotbar.
        private static string SplitItem(Array inventory, int slot, object item)
        {
            int stack = Int(Read(item, "stack")), half = stack / 2;
            if (half < 1) return "single";
            int target = -1;
            foreach (int i in Enumerable.Range(10, 40).Concat(Enumerable.Range(0, 10)))
                if (IsAir(inventory.GetValue(i))) { target = i; break; }
            if (target < 0) return "full";
            var part = cloneItem.Invoke(item, null);
            setStack(part, half);
            if (favoritedField != null) favoritedField.SetValue(part, false);
            setStack(item, stack - half);
            inventory.SetValue(part, target);
            return null;
        }

        private static string UseItem(object player, Array inventory, int slot, object item)
        {
            string kind = UseKind(item);
            if (kind == null) return "rules";
            if (Bool(pendingActions.Invoke(null, null)) || Bool(Read(player, "cursed")) || Bool(Read(player, "CCed")))
                return "busy";
            int before = Int(Read(item, "stack"));
            if (kind == "open")
            {
                // Lock boxes refuse without their key; the stack then stays unchanged.
                openContainer.Invoke(null, new object[] { inventory, 0, slot, player });
                var now = inventory.GetValue(slot);
                return !ReferenceEquals(now, item) || IsAir(item) || Int(Read(item, "stack")) != before ? null : "locked";
            }
            if (kind == "upgrade")
            {
                // The game applies these only in the middle of a swing with no item time yet
                // (InventoryBusy has already checked both are zero). Run the routine as in that
                // frame; it starts item time exactly when it applied the upgrade.
                itemAnimationField.SetValue(player, 1);
                try { upgradeUses[Int(Read(item, "type"))].Invoke(player, new[] { item }); }
                finally { itemAnimationField.SetValue(player, 0); }
                bool applied = Int(itemTimeField.GetValue(player)) > 0;
                itemTimeField.SetValue(player, 0); itemTimeMaxField.SetValue(player, 0);
                if (!applied) return "maxed";
                // The game consumes the item when its item time starts.
                if (before > 1) setStack(item, before - 1); else turnToAir.Invoke(item, DefaultArguments(turnToAir));
                PlayUseSound(player, item);
                return null;
            }
            if (kind == "heal" || kind == "mana")
            {
                // The game's quick heal / quick mana, only when it would pick this very item.
                var pick = (kind == "heal" ? healPick : manaPick).Invoke(player, null);
                if (!ReferenceEquals(pick, item)) return kind == "heal" ? "otherheal" : "othermana";
                if (Int(Read(player, kind == "heal" ? "potionDelay" : "manaPotionDelay")) > 0) return "cooldown";
                if (kind == "heal" && Int(Read(player, "statLife")) >= Int(Read(player, "statLifeMax2"))) return "fulllife";
                if (kind == "mana" && Int(Read(player, "statMana")) >= Int(Read(player, "statManaMax2"))) return "fullmana";
                (kind == "heal" ? quickHeal : quickMana).Invoke(player, null);
            }
            else
            {
                if (Int(countBuffs.Invoke(player, null)) >= BuffLimit(player)) return "buffsfull";
                var args = new object[] { item, 0 };
                if (!Bool(buffCheck.Invoke(player, args))) return "rules";
                buffUse.Invoke(player, new[] { item, args[1] });
                PlayUseSound(player, item);
            }
            return IsAir(item) || Int(Read(item, "stack")) != before ? null : "rules";
        }

        private static void PlayUseSound(object player, object item)
        {
            var sound = playSound == null ? null : Read(item, "UseSound");
            if (sound == null) return;
            var parameters = playSound.GetParameters();
            var call = new object[parameters.Length];
            call[0] = sound; call[1] = Read(player, "position");
            for (int i = 2; i < call.Length; i++) call[i] = parameters[i].DefaultValue;
            playSound.Invoke(null, call);
        }

        private static int BuffLimit(object player)
        {
            var limit = Read(player.GetType(), null, "maxBuffs");
            return limit == null ? 44 : Int(limit);
        }

        // Equipment extras: the game's accessory visibility ticks, pet and light toggles,
        // loadout switching and buff right-click removal.
        private static MethodInfo togglePet, toggleLight, switchLoadout, removeBuff;
        private static FieldInfo hiddenAccessories;

        private static void ConfigureEquipmentExtras(Assembly game)
        {
            var playerType = game.GetType("Terraria.Player");
            togglePet = playerType?.GetMethod("TogglePet", Flags, null, Type.EmptyTypes, null);
            toggleLight = playerType?.GetMethod("ToggleLight", Flags, null, Type.EmptyTypes, null);
            switchLoadout = playerType?.GetMethod("TrySwitchingLoadout", Flags, null, new[] { typeof(int) }, null);
            removeBuff = main.GetMethod("TryRemovingBuff", Flags, null, new[] { typeof(int), typeof(int) }, null);
            hiddenAccessories = playerType?.GetField("hideVisibleAccessory", Flags);
            if (hiddenAccessories != null && hiddenAccessories.FieldType != typeof(bool[])) hiddenAccessories = null;
            log("Equipment extras: " + string.Join(", ", new[] { hiddenAccessories != null ? "visibility" : null,
                togglePet != null ? "pet" : null, toggleLight != null ? "light" : null,
                switchLoadout != null ? "loadouts" : null, removeBuff != null ? "buffs" : null }.Where(n => n != null)));
        }

        private static MethodInfo slotUnlocked;
        private static void WriteEquipmentExtras(object player, Dictionary<string, object> payload)
        {
            if (!equipControl) return;
            if (hiddenAccessories != null) payload["hiddenAccessories"] = hiddenAccessories.GetValue(player);
            var misc = Read(player, "miscEquips") as Array;
            var hideMisc = Read(player, "hideMisc");
            if (slotUnlocked == null) slotUnlocked = player.GetType().GetMethod("IsItemSlotUnlockedAndUsable", Flags, null, new[] { typeof(int) }, null);
            if (slotUnlocked != null) payload["lockedSlots"] = Enumerable.Range(3, 7).Where(i => !Bool(slotUnlocked.Invoke(player, new object[] { i }))).ToArray();
            if (misc != null && misc.Length > 1 && hideMisc != null && togglePet != null && toggleLight != null)
            {
                var bit = hideMisc.GetType().GetProperties(Flags).FirstOrDefault(p => p.GetIndexParameters().Length == 1);
                payload["pet"] = IsAir(misc.GetValue(0)) ? "none" : Bool(bit?.GetValue(hideMisc, new object[] { 0 })) ? "hidden" : "shown";
                payload["light"] = IsAir(misc.GetValue(1)) ? "none" : Bool(bit?.GetValue(hideMisc, new object[] { 1 })) ? "hidden" : "shown";
            }
            var loadouts = Read(player, "Loadouts") as Array;
            if (switchLoadout != null && loadouts != null)
            {
                payload["loadout"] = Int(Read(player, "CurrentLoadoutIndex"));
                payload["loadouts"] = loadouts.Length;
            }
        }

        private static void EquipmentExtra(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            string action = Str(request["action"]);
            if (!equipControl || id <= 0) return;
            string reason = InventoryBusy(player, Read(player, "inventory") as Array);
            if (reason == null)
            {
                if (action == "visibility" && hiddenAccessories != null)
                {
                    // The game offers the visibility tick only on accessory slots.
                    int slot = Int(request["slot"]);
                    var hidden = (bool[])hiddenAccessories.GetValue(player);
                    if (slot < 3 || slot >= hidden.Length) reason = "slot";
                    else hidden[slot] = !hidden[slot];
                }
                else if (action == "pet" && togglePet != null) togglePet.Invoke(player, null);
                else if (action == "light" && toggleLight != null) toggleLight.Invoke(player, null);
                else if (action == "loadout" && switchLoadout != null)
                {
                    int before = Int(Read(player, "CurrentLoadoutIndex"));
                    switchLoadout.Invoke(player, new object[] { Int(request["index"]) });
                    if (Int(Read(player, "CurrentLoadoutIndex")) == before) reason = "rules";
                }
                else if (action == "buff" && removeBuff != null)
                {
                    int index = Int(request["index"]), type = Int(request["type"]);
                    var buffs = Read(player, "buffType") as int[];
                    if (buffs == null || index < 0 || index >= buffs.Length || buffs[index] != type) reason = "changed";
                    else
                    {
                        removeBuff.Invoke(null, new object[] { index, type });
                        if (buffs[index] == type && Int((Read(player, "buffTime") as int[])?[index] ?? 0) > 0) reason = "rules";
                    }
                }
                else reason = "slot";
            }
            InventoryResult(id, action, reason);
        }

        private static MethodInfo swapEquip, canSwapEquip, getItem, itemSpace;
        private static PropertyInfo canTakeItem;
        private static object quickTransfer;
        private static bool equipControl;

        // Equip and unequip through the game's own right-click and shift-click routines.
        private static void ConfigureEquipment(Assembly game, Type itemType)
        {
            var slotType = game.GetType("Terraria.UI.ItemSlot");
            var playerType = game.GetType("Terraria.Player");
            var settingsType = game.GetType("Terraria.GetItemSettings");
            var swap = slotType?.GetMethod("SwapEquip", Flags, null,
                new[] { itemType.MakeArrayType(), typeof(int), typeof(int) }, null);
            var can = slotType?.GetMethod("CanSwapEquip", Flags, null, new[] { itemType }, null);
            var settings = settingsType?.GetField("QuickTransferFromSlot", Flags);
            var get = settingsType == null ? null : playerType?.GetMethod("GetItem", Flags, null, new[] { itemType, settingsType }, null);
            var space = playerType?.GetMethod("ItemSpace", Flags, null, new[] { itemType }, null);
            var take = space?.ReturnType.GetProperty("CanTakeItemToPersonalInventory", Flags);
            if (swap == null || !swap.IsStatic || can == null || !can.IsStatic || can.ReturnType != typeof(bool) ||
                settings == null || !settings.IsStatic || get == null || get.IsStatic || get.ReturnType != itemType ||
                space == null || space.IsStatic || take == null || take.PropertyType != typeof(bool))
            {
                log("Equipment control unavailable: this Terraria build lacks the expected equip routines");
                return;
            }
            swapEquip = swap; canSwapEquip = can; getItem = get; itemSpace = space; canTakeItem = take;
            quickTransfer = settings.GetValue(null);
            equipControl = true;
            log("Equipment control enabled");
            ConfigureEquipmentExtras(game);
            ConfigureChests(game);
            ConfigureCrafting(game);
            ConfigureTown(game);
        }

        private static Func<object, object, bool> recipeAvailable;
        private static Func<object, int> recipeCount;
        private static MethodInfo collectOwned, craftItem, adjTiles, groupText, ownedCount, requirementsText;
        private static FieldInfo recipeCountField;
        private static bool craftControl;
        private const int MaxListedRecipes = 400;

        // Crafting uses the game's own checks and CraftingRequests.CraftItem with quick craft,
        // which hands the result to the inventory rather than the mouse cursor.
        private static void ConfigureCrafting(Assembly game)
        {
            var recipeType = game.GetType("Terraria.Recipe");
            var playerType = game.GetType("Terraria.Player");
            var meets = recipeType?.GetMethod("PlayerMeetsEnvironmentConditions", Flags, null,
                new[] { playerType, typeof(List<string>) }, null);
            var count = recipeType?.GetMethod("HowManyTimesCanRecipeBeCrafted", Flags, null, new[] { recipeType }, null);
            var collect = recipeType?.GetMethod("CollectItemsToCraftWithFrom", Flags, null, new[] { playerType }, null);
            var number = recipeType?.GetField("numRecipes", Flags);
            var craft = game.GetType("Terraria.GameContent.CraftingRequests")?.GetMethod("CraftItem", Flags, null,
                new[] { recipeType, typeof(int), typeof(bool) }, null);
            var adjacent = playerType?.GetMethod("AdjTiles", Flags, null, Type.EmptyTypes, null);
            if (meets == null || meets.IsStatic || meets.ReturnType != typeof(bool) || count == null || !count.IsStatic ||
                count.ReturnType != typeof(int) || collect == null || !collect.IsStatic || number == null || !number.IsStatic ||
                number.FieldType != typeof(int) || craft == null || !craft.IsStatic || adjacent == null || adjacent.IsStatic ||
                recipeType.GetField("createItem", Flags) == null || !(main.GetField("recipe", Flags)?.GetValue(null) is Array))
            {
                log("Crafting control unavailable: this Terraria build lacks the expected crafting routines");
                return;
            }
            // Compiled once: a recipe list check runs a few thousand of these.
            var r = Expression.Parameter(typeof(object), "recipe");
            var pl = Expression.Parameter(typeof(object), "player");
            recipeAvailable = Expression.Lambda<Func<object, object, bool>>(Expression.Call(Expression.Convert(r, recipeType), meets,
                Expression.Convert(pl, playerType), Expression.Constant(null, typeof(List<string>))), r, pl).Compile();
            recipeCount = Expression.Lambda<Func<object, int>>(Expression.Call(count, Expression.Convert(r, recipeType)), r).Compile();
            collectOwned = collect; craftItem = craft; adjTiles = adjacent; recipeCountField = number;
            // Optional: ingredient and station text for the recipe details view.
            groupText = recipeType.GetMethod("ProcessGroupsForText", Flags, null,
                new[] { typeof(int), typeof(string).MakeByRefType() }, null);
            var entry = recipeType.GetNestedType("RequiredItemEntry", Flags);
            ownedCount = entry == null ? null : recipeType.GetMethod("GetAvailableItemCount", Flags, null, new[] { entry }, null);
            requirementsText = main.GetMethod("GetRecipeRequirementsText", Flags, null, new[] { recipeType, typeof(bool) }, null);
            craftControl = true;
            log("Crafting control enabled");
            ConfigureBanners(game);
        }

        // Refreshes nearby stations and owned materials as the open inventory would each frame.
        private static void PrepareCrafting(object player)
        {
            adjTiles.Invoke(player, null);
            collectOwned.Invoke(null, new[] { player });
        }

        private static void SendRecipes(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            if (!craftControl || id <= 0) return;
            PrepareCrafting(player);
            var recipes = Static("recipe") as Array;
            var animations = Static("itemAnimations") as Array;
            int total = Math.Min(recipes.Length, Int(recipeCountField.GetValue(null)));
            var list = new List<object>();
            bool truncated = false;
            for (int i = 0; i < total; i++)
            {
                var recipe = recipes.GetValue(i);
                var item = Read(recipe, "createItem");
                int type = Int(Read(item, "type"));
                if (type <= 0) break;
                if (!recipeAvailable(recipe, player)) continue;
                int times = recipeCount(recipe);
                if (times <= 0) continue;
                if (list.Count >= MaxListedRecipes) { truncated = true; break; }
                list.Add(new { recipe = i, type, stack = Int(Read(item, "stack")), name = Str(Read(item, "Name")),
                    rare = Int(Read(item, "rare")), times, frames = AnimationFrames(animations, type) });
            }
            // Long item names can push a full list past one datagram; trim until it fits.
            while (true)
            {
                var payload = new { version = 1, kind = "recipes", token, requestId = id, recipes = list, truncated };
                if (list.Count == 0 || System.Text.Encoding.UTF8.GetByteCount(Encode(payload)) <= 60000)
                {
                    SendPacket(payload);
                    return;
                }
                list.RemoveRange(list.Count * 3 / 4, list.Count - list.Count * 3 / 4);
                truncated = true;
            }
        }

        // Ingredients as the game's crafting window lists them, with the amounts owned.
        private static void SendRecipeDetails(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), index = Int(request["recipe"]);
            if (!craftControl || id <= 0) return;
            var recipes = Static("recipe") as Array;
            if (index < 0 || index >= Math.Min(recipes.Length, Int(recipeCountField.GetValue(null)))) return;
            var recipe = recipes.GetValue(index);
            var result = Read(recipe, "createItem");
            if (Int(Read(result, "type")) != Int(request["type"]))
            {
                SendPacket(new { version = 1, kind = "recipe_details", token, requestId = id, changed = true });
                return;
            }
            PrepareCrafting(player);
            var required = Read(recipe, "requiredItem") as Array;
            var lookup = Read(recipe, "requiredItemQuickLookup") as Array;
            var ingredients = new List<object>();
            for (int i = 0; required != null && i < required.Length; i++)
            {
                var item = required.GetValue(i);
                if (IsAir(item)) break;
                int type = Int(Read(item, "type"));
                string name = Str(Read(item, "Name"));
                if (groupText != null)
                {
                    var args = new object[] { type, null };
                    if (Bool(groupText.Invoke(recipe, args)) && args[1] is string group) name = group;
                }
                int have = -1;
                if (ownedCount != null && lookup != null && i < lookup.Length)
                    have = Int(ownedCount.Invoke(null, new[] { lookup.GetValue(i) }));
                ingredients.Add(new { type, name, stack = Int(Read(item, "stack")), have });
            }
            string requires = requirementsText == null ? "" : Str(requirementsText.Invoke(null, new object[] { recipe, true }));
            string[] lines;
            try { lines = TooltipLines(result); }
            catch (Exception ex) when (ex is TargetInvocationException || ex is AmbiguousMatchException) { lines = new string[0]; }
            SendPacket(new { version = 1, kind = "recipe_details", token, requestId = id, name = Str(Read(result, "Name")),
                stack = Int(Read(result, "stack")), ingredients, requires, lines, stats = ItemStats(result) });
        }

        // The Guide's lookup: recipes that make an item, and recipes that use it, matched
        // with the game's own required-item test so recipe groups like "Any Wood" count.
        private static MethodInfo entryMatches;
        private static string IngredientText(object recipe)
        {
            var parts = new List<string>();
            var required = Read(recipe, "requiredItem") as Array;
            for (int i = 0; required != null && i < required.Length; i++)
            {
                var item = required.GetValue(i);
                if (IsAir(item)) break;
                int type = Int(Read(item, "type"));
                string name = Str(Read(item, "Name"));
                if (groupText != null)
                {
                    var args = new object[] { type, null };
                    if (Bool(groupText.Invoke(recipe, args)) && args[1] is string group) name = group;
                }
                parts.Add(name + " ×" + Int(Read(item, "stack")));
            }
            return string.Join(", ", parts);
        }

        // The Guide's item search: every item that a recipe makes or uses, by name.
        private static Dictionary<int, string> recipeItems;

        private static void ItemSearch(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            string text = Str(request["text"]).Trim();
            if (!craftControl || id <= 0 || text.Length == 0 || text.Length > 40) return;
            if (recipeItems == null)
            {
                recipeItems = new Dictionary<int, string>();
                var recipes = Static("recipe") as Array;
                int count = Math.Min(recipes.Length, Int(recipeCountField.GetValue(null)));
                for (int i = 0; i < count; i++)
                {
                    var recipe = recipes.GetValue(i);
                    var result = Read(recipe, "createItem");
                    int resultType = Int(Read(result, "type"));
                    if (resultType <= 0) break;
                    recipeItems[resultType] = Str(Read(result, "Name"));
                    var required = Read(recipe, "requiredItem") as Array;
                    for (int j = 0; required != null && j < required.Length; j++)
                    {
                        var item = required.GetValue(j);
                        if (IsAir(item)) break;
                        recipeItems[Int(Read(item, "type"))] = Str(Read(item, "Name"));
                    }
                }
            }
            var animations = Static("itemAnimations") as Array;
            var matches = recipeItems.Where(pair => pair.Value.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(pair => pair.Value.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(pair => pair.Value)
                .Take(40).Select(pair => new { type = pair.Key, name = pair.Value, frames = AnimationFrames(animations, pair.Key) }).ToArray();
            SendPacket(new { version = 1, kind = "item_search", token, requestId = id, text, items = matches });
        }

        private static void RecipeLookup(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), type = Int(request["type"]);
            if (!craftControl || id <= 0 || type <= 0) return;
            var recipes = Static("recipe") as Array;
            int count = Math.Min(recipes.Length, Int(recipeCountField.GetValue(null)));
            var makes = new List<object>();
            var uses = new List<object>();
            var animations = Static("itemAnimations") as Array;
            for (int i = 0; i < count && (makes.Count < 40 || uses.Count < 60); i++)
            {
                var recipe = recipes.GetValue(i);
                var result = Read(recipe, "createItem");
                int resultType = Int(Read(result, "type"));
                if (resultType <= 0) break;
                bool usesItem = false;
                var lookup = Read(recipe, "requiredItemQuickLookup") as Array;
                for (int j = 0; lookup != null && j < lookup.Length; j++)
                {
                    var entry = lookup.GetValue(j);
                    if (Int(Read(entry, "itemIdOrRecipeGroup")) == 0) break;
                    if (entryMatches == null) entryMatches = entry.GetType().GetMethod("Matches", Flags, null, new[] { typeof(int) }, null);
                    if (entryMatches != null && Bool(entryMatches.Invoke(entry, new object[] { type }))) { usesItem = true; break; }
                }
                bool makesItem = resultType == type;
                if (!makesItem && !usesItem) continue;
                var row = new { recipe = i, type = resultType, name = Str(Read(result, "Name")), stack = Int(Read(result, "stack")),
                    frames = AnimationFrames(animations, resultType), ingredients = IngredientText(recipe),
                    requires = requirementsText == null ? "" : Str(requirementsText.Invoke(null, new object[] { recipe, true })) };
                if (makesItem && makes.Count < 40) makes.Add(row);
                if (usesItem && uses.Count < 60) uses.Add(row);
            }
            // Keep the reply inside one datagram.
            while (true)
            {
                var packet = new { version = 1, kind = "recipe_lookup", token, requestId = id, type, makes, uses,
                    truncated = makes.Count >= 40 || uses.Count >= 60 };
                if (System.Text.Encoding.UTF8.GetByteCount(Encode(packet)) <= 60000 || uses.Count == 0) { SendPacket(packet); return; }
                uses.RemoveRange(uses.Count * 3 / 4, uses.Count - uses.Count * 3 / 4);
            }
        }

        // Earned kill banners, claimed through the game's own claim request.
        private static MethodInfo claimableBanners, requestBannerClaim, bannerToItem;
        private static void ConfigureBanners(Assembly game)
        {
            var banners = game.GetType("Terraria.GameContent.BannerSystem");
            claimableBanners = banners?.GetMethod("GetClaimableBannerCounts", Flags, null, Type.EmptyTypes, null);
            requestBannerClaim = banners?.GetMethod("RequestBannerClaim", Flags, null, new[] { typeof(int), typeof(int) }, null);
            bannerToItem = banners?.GetMethod("BannerToItem", Flags, null, new[] { typeof(int) }, null);
            if (claimableBanners == null || requestBannerClaim == null || bannerToItem == null) claimableBanners = null;
            log(claimableBanners == null ? "Banner claiming unavailable" : "Banner claiming enabled");
        }

        private static void SendBanners(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            if (claimableBanners == null || id <= 0) return;
            var counts = claimableBanners.Invoke(null, null) as ushort[];
            var list = new List<object>();
            var names = main.Assembly.GetType("Terraria.Lang")?.GetMethod("GetItemNameValue", Flags, null, new[] { typeof(int) }, null);
            for (int i = 1; counts != null && i < counts.Length && list.Count < 300; i++)
            {
                if (counts[i] == 0) continue;
                int type = Int(bannerToItem.Invoke(null, new object[] { i }));
                list.Add(new { banner = i, type, count = (int)counts[i], name = names == null ? "Banner" : Str(names.Invoke(null, new object[] { type })) });
            }
            SendPacket(new { version = 1, kind = "banners", token, requestId = id, banners = list });
        }

        private static void ClaimBanner(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), banner = Int(request["banner"]);
            if (claimableBanners == null || id <= 0) return;
            string reason = InventoryBusy(player, Read(player, "inventory") as Array);
            var counts = claimableBanners.Invoke(null, null) as ushort[];
            if (reason == null && (counts == null || banner <= 0 || banner >= counts.Length || counts[banner] == 0)) reason = "changed";
            if (reason == null)
            {
                int amount = Math.Max(1, Math.Min(counts[banner], Int(request["amount"])));
                // With the inventory open the game puts claimed banners on the cursor; the panel
                // claims as with the inventory closed, so they go straight to the player.
                var open = Member(main, "playerInventory") as FieldInfo;
                bool wasOpen = Bool(open?.GetValue(null));
                try
                {
                    open?.SetValue(null, false);
                    requestBannerClaim.Invoke(null, new object[] { banner, amount });
                }
                finally { open?.SetValue(null, wasOpen); }
            }
            InventoryResult(id, "banner", reason);
        }

        private static void Craft(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), index = Int(request["recipe"]);
            int amount = Math.Max(1, Math.Min(9999, Int(request["amount"])));
            if (!craftControl || id <= 0) return;
            string reason = InventoryBusy(player, Read(player, "inventory") as Array);
            var recipes = Static("recipe") as Array;
            object recipe = null;
            if (reason == null && (index < 0 || index >= Math.Min(recipes.Length, Int(recipeCountField.GetValue(null)))))
                reason = "slot";
            if (reason == null)
            {
                recipe = recipes.GetValue(index);
                if (Int(Read(Read(recipe, "createItem"), "type")) != Int(request["type"])) reason = "changed";
            }
            bool onCursor = false;
            if (reason == null)
            {
                PrepareCrafting(player);
                int times = recipeAvailable(recipe, player) ? recipeCount(recipe) : 0;
                if (times <= 0) reason = "missing";
                else
                {
                    craftItem.Invoke(null, new object[] { recipe, Math.Min(amount, times), true });
                    // Quick craft leaves the result on the cursor only when the inventory has no room.
                    onCursor = !IsAir(Static("mouseItem"));
                }
            }
            if (reason == null) { nextItems = 0; }
            SendPacket(new { version = 1, kind = "inventory_result", token, requestId = id, action = "craft",
                ok = reason == null, merged = false, onCursor, reason = reason ?? "" });
        }

        private static MethodInfo currentContainer, tryPlacingInChest, lootAll, depositAll, quickStack, restock;
        private static bool chestControl;

        // Chest, piggy bank, safe, forge and void vault buttons are the game's own ChestUI routines.
        private static void ConfigureChests(Assembly game)
        {
            var itemType = game.GetType("Terraria.Item");
            var chestType = game.GetType("Terraria.Chest");
            var ui = game.GetType("Terraria.UI.ChestUI");
            var container = game.GetType("Terraria.Player")?.GetMethod("GetCurrentContainer", Flags, null, Type.EmptyTypes, null);
            Func<string, Type[], MethodInfo> find = (name, types) =>
            {
                var m = ui?.GetMethod(name, Flags, null, types, null);
                return m != null && m.IsStatic ? m : null;
            };
            var place = find("TryPlacingInChest", new[] { itemType.MakeArrayType(), typeof(int), typeof(bool), typeof(int) });
            var loot = find("LootAll", Type.EmptyTypes);
            var deposit = find("DepositAll", Type.EmptyTypes);
            var stack = find("QuickStack", new[] { typeof(bool) });
            var refill = find("Restock", Type.EmptyTypes);
            if (chestType == null || container == null || container.IsStatic || container.ReturnType != chestType ||
                chestType.GetField("item", Flags)?.FieldType != itemType.MakeArrayType() ||
                chestType.GetField("maxItems", Flags)?.FieldType != typeof(int) ||
                place == null || place.ReturnType != typeof(bool) || loot == null || deposit == null || stack == null || refill == null)
            {
                log("Chest control unavailable: this Terraria build lacks the expected chest routines");
                return;
            }
            currentContainer = container; tryPlacingInChest = place;
            lootAll = loot; depositAll = deposit; quickStack = stack; restock = refill;
            chestControl = true;
            log("Chest control enabled");
        }

        // The open container's items, limited to its usable size; null when none is open.
        private static Array ContainerItems(object player, out int size)
        {
            size = 0;
            if (currentContainer == null || Int(Read(player, "chest")) == -1) return null;
            var chest = currentContainer.Invoke(player, null);
            var items = Read(chest, "item") as Array;
            if (items == null) return null;
            size = Math.Max(0, Math.Min(items.Length, Int(Read(chest, "maxItems"))));
            return items;
        }

        private static void WriteContainer(object player, Dictionary<string, object> payload, Array animations, bool full)
        {
            if (!chestControl) return;
            int id = Int(Read(player, "chest"));
            var items = ContainerItems(player, out int size);
            if (items == null) { if (shownChest != -1) Container.Reset(); shownChest = -1; return; }
            // A different container may hold identical items; always resend on a switch.
            if (id != shownChest) { Container.Reset(); full = true; shownChest = id; }
            Container.Write(payload, "chest", items, animations, full, null, size);
            if (!payload.ContainsKey("chest")) return;
            payload["chestSize"] = size;
            payload["chestName"] = id >= 0 ? Str(Read(currentContainer.Invoke(player, null), "name")) : "";
        }

        private static string ChestCheck(object player, Dictionary<string, object> request, out Array items, out int size)
        {
            items = null; size = 0;
            var inventory = Read(player, "inventory") as Array;
            string reason = InventoryBusy(player, inventory);
            if (reason != null) return reason;
            int id = Int(Read(player, "chest"));
            if (!chestControl || id == -1 || id != Int(request["chest"])) return "closed";
            items = ContainerItems(player, out size);
            return items == null ? "closed" : null;
        }

        private static void TakeFromChest(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), slot = Int(request["slot"]);
            if (id <= 0) return;
            string reason = ChestCheck(player, request, out Array items, out int size);
            if (reason == null && (slot < 0 || slot >= size)) reason = "slot";
            if (reason == null)
            {
                var item = items.GetValue(slot);
                if (IsAir(item) || Int(Read(item, "type")) != Int(request["type"])) reason = "changed";
                else if (Bool(Read(item, "favorited"))) reason = "favorite";
                else if (!Bool(canTakeItem.GetValue(itemSpace.Invoke(player, new[] { item }), null))) reason = "full";
                else
                {
                    // The game's shift-click from a container slot.
                    var rest = getItem.Invoke(player, new[] { item, quickTransfer });
                    items.SetValue(rest, slot);
                    if (!IsAir(rest)) reason = "full";
                }
            }
            InventoryResult(id, "take", reason);
        }

        private static void StoreInChest(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), slot = Int(request["slot"]);
            if (id <= 0) return;
            string reason = ChestCheck(player, request, out _, out _);
            var inventory = Read(player, "inventory") as Array;
            if (reason == null && (slot < 0 || slot >= CursorSlot)) reason = "slot";
            if (reason == null)
            {
                var item = inventory.GetValue(slot);
                if (IsAir(item) || Int(Read(item, "type")) != Int(request["type"])) reason = "changed";
                else if (Bool(Read(item, "favorited"))) reason = "favorite";
                // The game's shift-click into an open container: check first, then place.
                else if (!Bool(tryPlacingInChest.Invoke(null, new object[] { inventory, slot, true, 0 }))) reason = "chestfull";
                else tryPlacingInChest.Invoke(null, new object[] { inventory, slot, false, 0 });
            }
            InventoryResult(id, "store", reason);
        }

        private static void ChestAction(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            string action = Str(request["action"]);
            if (id <= 0) return;
            string reason = ChestCheck(player, request, out _, out _);
            if (reason == null)
            {
                if (action == "loot") lootAll.Invoke(null, null);
                else if (action == "deposit") depositAll.Invoke(null, null);
                else if (action == "stack") quickStack.Invoke(null, new object[] { false });
                else if (action == "restock") restock.Invoke(null, null);
                else reason = "slot";
            }
            InventoryResult(id, action, reason);
        }

        // Where the player is, for the panel's backdrop: the most specific biome first, as the
        // game's own background picks it, then the depth layer.
        private static readonly string[][] ZoneOrder = {
            new[] { "underworld", "ZoneUnderworldHeight" }, new[] { "dungeon", "ZoneDungeon" },
            new[] { "mushroom", "ZoneGlowshroom" }, new[] { "corruption", "ZoneCorrupt" },
            new[] { "crimson", "ZoneCrimson" }, new[] { "hallow", "ZoneHallow" }, new[] { "jungle", "ZoneJungle" },
            new[] { "snow", "ZoneSnow" }, new[] { "desert", "ZoneDesert" }, new[] { "ocean", "ZoneBeach" },
            new[] { "space", "ZoneSkyHeight" }, new[] { "caverns", "ZoneRockLayerHeight" },
            new[] { "underground", "ZoneDirtLayerHeight" } };

        private static object Surroundings(object player)
        {
            string zone = "forest";
            bool deep = Bool(Read(player, "ZoneRockLayerHeight")) || Bool(Read(player, "ZoneDirtLayerHeight"));
            foreach (var pair in ZoneOrder)
            {
                if (!Bool(Read(player, pair[1]))) continue;
                zone = pair[0];
                break;
            }
            bool underworld = zone == "underworld", day = Bool(Static("dayTime"));
            if (!linked) return new { zone, deep = deep || underworld, day, rain = Bool(Static("raining")) };
            return new { zone, deep = deep || underworld, day, rain = Bool(Static("raining")), snow = Bool(Read(player, "ZoneSnow")),
                time = Convert.ToDouble(Static("time")) / (day ? 54000.0 : 32400.0), lightning = Convert.ToSingle(Static("lightning")),
                surface = (int)Convert.ToDouble(Static("worldSurface")), layers = Layers(player, underworld, deep) };
        }

        // Inventory filter chips, as in the Android companion: 1 weapons, 2 tools, 3 armour and
        // accessories, 4 potions, 5 blocks and walls, 0 anything else.
        private static int ItemCategory(object item)
        {
            if (Int(Read(item, "pick")) > 0 || Int(Read(item, "axe")) > 0 || Int(Read(item, "hammer")) > 0 ||
                Int(Read(item, "fishingPole")) > 0) return 2;
            if (Int(Read(item, "damage")) > 0 && Int(Read(item, "ammo")) == 0 && !Bool(Read(item, "consumable"))) return 1;
            if (Int(Read(item, "headSlot")) >= 0 || Int(Read(item, "bodySlot")) >= 0 || Int(Read(item, "legSlot")) >= 0 ||
                Bool(Read(item, "accessory"))) return 3;
            if (Bool(Read(item, "consumable")) && (Int(Read(item, "healLife")) > 0 || Int(Read(item, "healMana")) > 0 ||
                Int(Read(item, "buffType")) > 0)) return 4;
            if (Int(Read(item, "createTile")) >= 0 || Int(Read(item, "createWall")) > 0) return 5;
            return 0;
        }

        private static bool Equippable(object item)
        {
            try { return Bool(canSwapEquip.Invoke(null, new[] { item })); }
            catch (TargetInvocationException) { return false; }
        }

        private static string InventoryBusy(object player, Array inventory)
        {
            if (inventory == null || inventory.Length <= CursorSlot) return "slot";
            if (Bool(Read(player, "dead")) || Int(Read(player, "itemAnimation")) > 0 ||
                Int(Read(player, "itemTime")) > 0 || !IsAir(Static("mouseItem")) || !IsAir(inventory.GetValue(CursorSlot)))
                return "busy";
            return null;
        }

        private static void InventoryResult(int id, string action, string reason, bool merged = false)
        {
            if (reason == null) { nextItems = 0; RefreshRecipes(); }
            SendPacket(new { version = 1, kind = "inventory_result", token, requestId = id, action,
                ok = reason == null, merged, reason = reason ?? "" });
        }

        private static void RefreshRecipes()
        {
            if (findRecipes == null) return;
            try { findRecipes.Invoke(null, DefaultArguments(findRecipes)); }
            catch (TargetInvocationException ex) { log("Recipe refresh failed: " + ex.InnerException); findRecipes = null; }
        }

        private static void EquipInventoryItem(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), slot = Int(request["slot"]);
            if (!equipControl || id <= 0) return;
            var inventory = Read(player, "inventory") as Array;
            string reason = InventoryBusy(player, inventory);
            if (reason == null && (slot < 0 || slot >= CursorSlot)) reason = "slot";
            if (reason == null)
            {
                var item = inventory.GetValue(slot);
                if (IsAir(item) || Int(Read(item, "type")) != Int(request["type"])) reason = "changed";
                else if (!Equippable(item)) reason = "rules";
                else
                {
                    swapEquip.Invoke(null, new object[] { inventory, 0, slot });
                    // SwapEquip reports success only internally; a successful swap replaces the slot's item.
                    if (ReferenceEquals(item, inventory.GetValue(slot))) reason = "rules";
                }
            }
            InventoryResult(id, "equip", reason);
        }

        // Matches the game's quick trash: the item replaces whatever the trash can held.
        private static void TrashInventoryItem(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), slot = Int(request["slot"]);
            if (trashField == null || id <= 0) return;
            var inventory = Read(player, "inventory") as Array;
            string reason = InventoryBusy(player, inventory);
            if (reason == null && (slot < 0 || slot >= CursorSlot)) reason = "slot";
            if (reason == null)
            {
                var item = inventory.GetValue(slot);
                var trash = trashField.GetValue(player);
                int trashType = IsAir(trash) ? 0 : Int(Read(trash, "type"));
                if (IsAir(item) || Int(Read(item, "type")) != Int(request["type"]) || trashType != Int(request["trashType"]))
                    reason = "changed";
                else if (Bool(Read(item, "favorited"))) reason = "favorite";
                else
                {
                    // Move the existing object instead of cloning it; the emptied slot gets a fresh item.
                    trashField.SetValue(player, item);
                    inventory.SetValue(Activator.CreateInstance(item.GetType()), slot);
                }
            }
            InventoryResult(id, "trash", reason);
        }

        private static void UnequipItem(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), slot = Int(request["slot"]);
            string container = Str(request["container"]);
            if (!equipControl || id <= 0 || (container != "armor" && container != "dye" &&
                container != "miscEquips" && container != "miscDyes")) return;
            string reason = InventoryBusy(player, Read(player, "inventory") as Array);
            var slots = Read(player, container) as Array;
            if (reason == null && (slots == null || slot < 0 || slot >= slots.Length)) reason = "slot";
            if (reason == null)
            {
                var item = slots.GetValue(slot);
                if (IsAir(item) || Int(Read(item, "type")) != Int(request["type"])) reason = "changed";
                else if (!Bool(canTakeItem.GetValue(itemSpace.Invoke(player, new[] { item }), null))) reason = "full";
                else
                {
                    var rest = getItem.Invoke(player, new[] { item, quickTransfer });
                    slots.SetValue(rest, slot);
                    if (!IsAir(rest)) reason = "full";
                }
            }
            InventoryResult(id, "unequip", reason);
        }

        private static bool IsAir(object item) =>
            item == null || Int(Read(item, "type")) <= 0 || Int(Read(item, "stack")) <= 0;

        private static bool ValidSlot(int slot) =>
            (slot >= 0 && slot < CursorSlot) || (slot == TrashSlot && trashField != null);
        private static object GetSlot(object player, Array inventory, int slot) =>
            slot == TrashSlot ? trashField.GetValue(player) : inventory.GetValue(slot);
        private static void SetSlot(object player, Array inventory, int slot, object item)
        {
            if (slot == TrashSlot) trashField.SetValue(player, item);
            else inventory.SetValue(item, slot);
        }

        // The coin and ammo columns accept only what the game's own slot rules allow.
        // Like the game's quick trash, favorited items never go into the trash can.
        private static bool Accepts(int slot, object item)
        {
            if (IsAir(item) || slot < CoinSlots) return true;
            if (slot == TrashSlot) return !Bool(Read(item, "favorited"));
            if (slot < AmmoSlots) return Bool(isACoin.GetValue(item, null));
            return Bool(fitsAmmoSlot.Invoke(item, null));
        }

        private static void MoveInventoryItem(object player, Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]);
            if (turnToAir == null || id <= 0 || !request.ContainsKey("from") || !request.ContainsKey("to")) return;
            int from = Int(request["from"]), to = Int(request["to"]);
            string reason = null;
            var inventory = Read(player, "inventory") as Array;
            if (from == to || !ValidSlot(from) || !ValidSlot(to)) reason = "slot";
            else reason = InventoryBusy(player, inventory);
            object source = null, target = null;
            if (reason == null)
            {
                source = GetSlot(player, inventory, from);
                target = GetSlot(player, inventory, to);
                int sourceType = IsAir(source) ? 0 : Int(Read(source, "type"));
                int targetType = IsAir(target) ? 0 : Int(Read(target, "type"));
                // The panel's view may be up to one refresh old. Refuse instead of guessing.
                if (sourceType == 0 || sourceType != Int(request["fromType"]) || targetType != Int(request["toType"]))
                    reason = "changed";
                else if (!Accepts(to, source) || !Accepts(from, target)) reason = "rules";
            }
            bool merged = false;
            if (reason == null)
            {
                int max = Int(Read(target, "maxStack"));
                if (!IsAir(target) && Int(Read(source, "type")) == Int(Read(target, "type")) && max > 1 &&
                    Int(Read(target, "stack")) < max)
                {
                    int moved = Math.Min(Int(Read(source, "stack")), max - Int(Read(target, "stack")));
                    setStack(target, Int(Read(target, "stack")) + moved);
                    setStack(source, Int(Read(source, "stack")) - moved);
                    if (Int(Read(source, "stack")) <= 0) turnToAir.Invoke(source, DefaultArguments(turnToAir));
                    merged = true;
                }
                else
                {
                    // Item is a reference type; swapping array entries is how the game swaps slots.
                    SetSlot(player, inventory, from, target);
                    SetSlot(player, inventory, to, source);
                }
            }
            InventoryResult(id, "move", reason, merged);
        }

        // A request changes only the companion's map viewport, never the game or its camera.
        // Info accessory readings, built from the same fields and text keys the game's info bar uses.
        private static MethodInfo textValue, npcName, mapObjectName, tileToLookup, bannerToNpc, killCount,
            getDps, optionsOpen, optionsClose;
        private static Array interText;
        private static Type sandstorm;
        private static bool pausedByPanel, inventoryBeforePause;
        private static readonly string[] MoonPhases = { "FullMoon", "WaningGibbous", "ThirdQuarter", "WaningCrescent",
            "NewMoon", "WaxingCrescent", "FirstQuarter", "WaxingGibbous" };

        private static void ConfigureInfo(Assembly game)
        {
            textValue = game.GetType("Terraria.Localization.Language")?.GetMethod("GetTextValue", Flags, null,
                new[] { typeof(string), typeof(object[]) }, null);
            var langType = game.GetType("Terraria.Lang");
            interText = langType?.GetField("inter", Flags)?.GetValue(null) as Array;
            npcName = langType?.GetMethod("GetNPCNameValue", Flags, null, new[] { typeof(int) }, null);
            mapObjectName = langType?.GetMethod("GetMapObjectName", Flags, null, new[] { typeof(int) }, null);
            tileToLookup = game.GetType("Terraria.Map.MapHelper")?.GetMethod("TileToLookup", Flags, null, new[] { typeof(int), typeof(int) }, null);
            var banners = game.GetType("Terraria.GameContent.BannerSystem");
            bannerToNpc = banners?.GetMethod("BannerToNPC", Flags, null, new[] { typeof(int) }, null);
            killCount = banners?.GetMethod("GetKillCount", Flags, null, new[] { typeof(int) }, null);
            getDps = game.GetType("Terraria.Player")?.GetMethod("getDPS", Flags, null, Type.EmptyTypes, null);
            sandstorm = game.GetType("Terraria.GameContent.Events.Sandstorm");
            var options = game.GetType("Terraria.IngameOptions");
            optionsOpen = options?.GetMethod("Open", Flags, null, Type.EmptyTypes, null);
            optionsClose = options?.GetMethod("Close", Flags, null, Type.EmptyTypes, null);
            if (textValue == null || interText == null) log("Info accessory readings unavailable");
        }

        private static string T(string key, params object[] args) =>
            Str(textValue.Invoke(null, new object[] { "GameUI." + key, args }));

        private static string Label(int index) =>
            interText != null && index < interText.Length ? Str(Read(interText.GetValue(index), "Value")) : "";

        private static List<object> InfoReadings(object player)
        {
            var list = new List<object>();
            if (textValue == null || interText == null) return list;
            var hidden = Read(player, "hideInfo") as bool[];
            bool inventory = Bool(Static("playerInventory"));
            bool Shown(int index) => hidden == null || index >= hidden.Length || !hidden[index] || inventory;
            void Add(int icon, int label, string text) { if (!string.IsNullOrEmpty(text)) list.Add(new { icon, name = Label(label), text }); }
            var position = Read(player, "position");
            float px = Convert.ToSingle(Read(position, "X")), py = Convert.ToSingle(Read(position, "Y"));
            int width = Int(Read(player, "width")), height = Int(Read(player, "height"));

            int watch = Int(Read(player, "accWatch"));
            if (watch > 0 && Shown(0))
            {
                double hours = Convert.ToDouble(Static("time"));
                double watchTime = Convert.ToDouble(Read(player, "accWatchTime"));
                if (watchTime != 0.0) hours = watchTime;
                if (!Bool(Static("dayTime"))) hours += 54000.0;
                hours = hours / 86400.0 * 24.0 - 7.5 - 12.0;
                if (hours < 0.0) hours += 24.0;
                string half = Str(textValue.Invoke(null, new object[] { hours >= 12.0 ? "GameUI.TimePastMorning" : "GameUI.TimeAtMorning", new object[0] }));
                int hour = (int)hours, minutes = (int)((hours - hour) * 60.0);
                string minuteText = watch == 1 ? "00" : watch == 2 ? (minutes < 30 ? "00" : "30") : minutes.ToString("00");
                if (hour > 12) hour -= 12;
                if (hour == 0) hour = 12;
                Add(0, 95, hour + ":" + minuteText + " " + half);
            }
            if (Bool(Read(player, "accWeatherRadio")) && Shown(1))
            {
                float rain = Convert.ToSingle(Static("maxRaining"));
                int clouds = Int(Static("numClouds"));
                string text = Bool(Static("IsItStorming")) ? T("Storm") : rain > 0.6 ? T("HeavyRain") : rain >= 0.2 ? T("Rain")
                    : rain > 0f ? T("LightRain") : Convert.ToSingle(Static("cloudBGActive")) > 0f ? T("Overcast")
                    : clouds > 90 ? T("MostlyCloudy") : clouds > 55 ? T("Cloudy") : clouds <= 15 ? T("Clear") : T("PartlyCloudy");
                int wind = (int)(Convert.ToSingle(Static("windSpeedCurrent")) * 50f);
                if (wind < 0) text += T("EastWind", Math.Abs(wind));
                else if (wind > 0) text += T("WestWind", wind);
                if (sandstorm != null && Bool(Read(sandstorm, null, "Happening"))) text += " · " + T("Sandstorm");
                Add(1, 96, text);
            }
            if (Bool(Read(player, "accCalendar")) && Shown(7))
            {
                int phase = Int(Static("moonPhase"));
                Add(Bool(Static("eclipse")) && Bool(Static("dayTime")) ? 8 : 7, 102, phase >= 0 && phase < 8 ? T(MoonPhases[phase]) : "");
            }
            if (Bool(Read(player, "accFishFinder")) && Shown(2)) Add(2, 97, Str(Read(player, "displayedFishingInfo")));
            if (Bool(Read(player, "accOreFinder")) && Shown(10))
            {
                int ore = Int(Read(Static("PlayerSceneMetrics"), "BestOreType"));
                string text = T("NoTreasureNearby");
                if (ore > 0 && mapObjectName != null && tileToLookup != null)
                    text = T("OreDetected", Str(mapObjectName.Invoke(null, new[] { tileToLookup.Invoke(null, new object[] { ore, 0 }) })));
                Add(10, 104, text);
            }
            var npcs = Static("npc") as Array;
            if (Bool(Read(player, "accCritterGuide")) && Shown(11))
            {
                int index = Int(Read(player, "accCritterGuideNumber"));
                var npc = npcs != null && index >= 0 && index < npcs.Length ? npcs.GetValue(index) : null;
                Add(11, 105, npc != null && Bool(Read(npc, "active")) && Int(Read(npc, "rarity")) > 0
                    ? Str(Read(npc, "GivenOrTypeName")) : T("NoRareCreatures"));
            }
            if (Bool(Read(player, "accThirdEye")) && Shown(5))
            {
                int enemies = Int(Read(player, "accThirdEyeNumber"));
                Add(5, 100, enemies == 0 ? T("NoEnemiesNearby") : enemies == 1 ? T("OneEnemyNearby") : T("EnemiesNearby", enemies));
            }
            if (Bool(Read(player, "accJarOfSouls")) && Shown(6))
            {
                int banner = Int(Read(player, "lastCreatureHit"));
                Add(6, 101, banner <= 0 || npcName == null || bannerToNpc == null || killCount == null ? T("NoKillCount")
                    : Str(npcName.Invoke(null, new[] { bannerToNpc.Invoke(null, new object[] { banner }) })) + ": " +
                      Int(killCount.Invoke(null, new object[] { banner })));
            }
            if (Bool(Read(player, "accDreamCatcher")) && Shown(12) && getDps != null)
            {
                int dps = Int(getDps.Invoke(player, null));
                Add(12, 106, dps == 0 ? T("NoDPS") : T("DPS", dps));
            }
            if (Bool(Read(player, "accStopwatch")) && Shown(9))
            {
                // The game's info bar keeps a rolling average in speedSlice; its tail holds the last average.
                var slices = Read(player, "speedSlice") as float[];
                if (slices != null && slices.Length > 0)
                {
                    float speed = slices[slices.Length - 1] * 216000f / 42240f;
                    if (!Bool(Read(player, "merman")) && !Bool(Read(player, "ignoreWater")))
                    {
                        if (Bool(Read(player, "honeyWet"))) speed /= 4f;
                        else if (Bool(Read(player, "shimmerWet"))) speed *= 0.375f;
                        else if (Bool(Read(player, "wet")) && !Bool(Read(player, "trident"))) speed /= 2f;
                    }
                    Add(9, 103, T("Speed", Math.Round(speed)));
                }
            }
            int maxX = Int(Static("maxTilesX")), maxY = Int(Static("maxTilesY"));
            if (Int(Read(player, "accCompass")) > 0 && Shown(3))
            {
                int east = (int)((px + width / 2) * 2f / 16f - maxX);
                Add(3, 98, east > 0 ? T("CompassEast", east) : east < 0 ? T("CompassWest", -east) : T("CompassCenter"));
            }
            if (Int(Read(player, "accDepthMeter")) > 0 && Shown(4))
            {
                double surface = Convert.ToDouble(Static("worldSurface")), rock = Convert.ToDouble(Static("rockLayer"));
                float bottom = py + height;
                int depth = (int)((double)(bottom * 2f / 16f) - surface * 2.0);
                float scale = maxX / 4200f; scale *= scale;
                float space = (float)(((py + height / 2f) / 16f - (65f + 10f * scale)) / (surface / 5.0));
                string layer = bottom > (maxY - 204) * 16 ? T("LayerUnderworld") : bottom > rock * 16.0 ? T("LayerCaverns")
                    : depth > 0 ? T("LayerUnderground") : space >= 1f ? T("LayerSurface") : T("LayerSpace");
                depth = Math.Abs(depth);
                Add(4, 99, (depth != 0 ? T("Depth", depth) : T("DepthLevel")) + " " + layer);
            }
            return list;
        }

        // A failing reading must never stop the state packets; it is switched off instead.
        private static List<object> SafeInfoReadings(object player)
        {
            try { return InfoReadings(player); }
            catch (Exception ex)
            {
                log("Info accessory readings disabled: " + (ex.InnerException ?? ex).Message);
                textValue = null;
                return new List<object>();
            }
        }

        // Pausing opens the game's own in-game settings, which pauses single-player.
        private static void SetPause(bool on)
        {
            if (optionsOpen == null || optionsClose == null) return;
            bool open = Bool(Static("ingameOptionsWindow"));
            if (on && !open)
            {
                inventoryBeforePause = Bool(Static("playerInventory"));
                optionsOpen.Invoke(null, null);
                pausedByPanel = true;
            }
            else if (!on && open && pausedByPanel)
            {
                optionsClose.Invoke(null, null);
                (Member(main, "playerInventory") as FieldInfo)?.SetValue(null, inventoryBeforePause);
                pausedByPanel = false;
            }
            else if (!on && open) optionsClose.Invoke(null, null);
            if (!Bool(Static("ingameOptionsWindow"))) pausedByPanel = false;
        }

        // Optional top-screen HUD hiding. Only the parts the panel shows are hidden, and
        // only while the panel is heard from; otherwise the game's own layers return.
        private const int HudBars = 1, HudHotbar = 2, HudMinimap = 4, HudDialog = 8;
        // Applied only while a conversation or a shop is open, which the panel then shows.
        private const int HudTalking = 16, HudShopping = 32;
        private static int hudConfigured, hudRequested, hudApplied = -1, hudBase;
        private static long panelSeen = -100000;
        private static FieldInfo hudListField, hudNameField, minimapHeight;
        private static IList hudList;
        private static object[] hudOriginal;
        private static object breathLayer;
        private static Action drawBreath, clearBuffs;

        private static int ParseHud(string value)
        {
            if (string.IsNullOrEmpty(value) || value == "0") return 0;
            if (value == "1" || value == "all") return HudBars | HudHotbar | HudMinimap | HudDialog;
            int mask = 0;
            foreach (var part in value.Split(','))
            {
                var name = part.Trim();
                if (name == "bars") mask |= HudBars;
                else if (name == "hotbar") mask |= HudHotbar;
                else if (name == "minimap") mask |= HudMinimap;
                else if (name == "dialog") mask |= HudDialog;
            }
            return mask;
        }

        private static void ConfigureHud(Assembly game)
        {
            if (hudRequested == 0) return;
            try
            {
                var layerType = game.GetType("Terraria.UI.GameInterfaceLayer");
                var legacyType = game.GetType("Terraria.UI.LegacyGameInterfaceLayer");
                var drawType = game.GetType("Terraria.UI.GameInterfaceDrawMethod");
                hudListField = main.GetField("_gameInterfaceLayers", Flags);
                hudNameField = layerType?.GetField("Name", Flags);
                minimapHeight = main.GetField("mH", Flags);
                var breath = main.GetMethod("DrawInterface_Resources_Breath", Flags, null, Type.EmptyTypes, null);
                var clear = main.GetMethod("DrawInterface_Resources_ClearBuffs", Flags, null, Type.EmptyTypes, null);
                var scaleField = layerType?.GetField("ScaleType", Flags);
                if (legacyType == null || drawType == null || hudListField == null || hudNameField == null ||
                    minimapHeight == null || breath == null || clear == null || scaleField == null || !breath.IsStatic || !clear.IsStatic)
                    throw new MissingMemberException("HUD layer members");
                drawBreath = (Action)Delegate.CreateDelegate(typeof(Action), breath);
                clearBuffs = (Action)Delegate.CreateDelegate(typeof(Action), clear);
                var uiScale = Enum.Parse(scaleField.FieldType, "UI");
                var draw = Delegate.CreateDelegate(drawType, typeof(Telemetry).GetMethod(nameof(DrawBreathOnly), Flags));
                breathLayer = Activator.CreateInstance(legacyType, "TerrariaDS: Breath", draw, uiScale);
                hudConfigured = hudRequested;
                log("HUD hiding enabled while the panel is connected");
            }
            catch (Exception ex)
            {
                hudRequested = 0;
                log("HUD hiding unavailable: " + ex.Message);
            }
        }

        // Replaces the resource bar layer: keeps the breath meter, skips hearts, mana and buffs.
        private static bool DrawBreathOnly()
        {
            drawBreath();
            clearBuffs();
            return true;
        }

        // With the HUD hidden, the controller's inventory button (Y) cycles the panel's tabs
        // instead of opening the game's inventory, as in the Android companion. Only a plain
        // open from gameplay is taken over; chests, shops and conversations behave as usual.
        private static FieldInfo playerInventoryField;
        private static Type playerInputType;
        private static bool inventoryWasOpen, controllerTabs = true;

        private static void InterceptInventoryButton()
        {
            if (hudApplied <= 0 || !controllerTabs) return;
            try
            {
                if (Bool(Static("gameMenu"))) return;
                if (playerInventoryField == null)
                {
                    playerInventoryField = main.GetField("playerInventory", Flags);
                    playerInputType = main.Assembly.GetType("Terraria.GameInput.PlayerInput");
                    if (playerInventoryField == null || playerInventoryField.FieldType != typeof(bool) || playerInputType == null)
                        throw new MissingMemberException("Main.playerInventory or PlayerInput");
                }
                bool open = (bool)playerInventoryField.GetValue(null);
                bool opened = open && !inventoryWasOpen;
                inventoryWasOpen = open;
                if (!opened || !Bool(Read(playerInputType, null, "UsingGamepad"))) return;
                var pressed = Read(Read(playerInputType, null, "Triggers"), "JustPressed");
                if (pressed == null || !Bool(Read(pressed, "Inventory"))) return;
                var player = Static("LocalPlayer");
                if (player == null || Int(Read(player, "chest")) != -1 || Int(Read(player, "talkNPC")) != -1) return;
                // This runs after the game's update and before it draws, so the inventory never shows.
                playerInventoryField.SetValue(null, false);
                inventoryWasOpen = false;
                SendPacket(new { version = 1, kind = "controller", token, action = "next_tab" });
            }
            catch (Exception ex)
            {
                controllerTabs = false;
                log("Controller tab cycling disabled: " + ex.Message);
            }
        }

        private static void ApplyHud(int mask)
        {
            if (hudRequested == 0) return;
            if ((mask & HudDialog) != 0 && townControl)
            {
                // Hide the conversation box and the shop (it is drawn with the inventory)
                // while the panel's Nearby tab shows them. Signs keep their dialog.
                var player = Static("LocalPlayer");
                if (player != null && Int(Read(player, "talkNPC")) != -1)
                {
                    mask |= HudTalking;
                    if (shopControl && Int(Static("npcShop")) > 0) mask |= HudShopping;
                }
            }
            var instance = Static("instance");
            var list = instance == null ? null : hudListField.GetValue(instance) as IList;
            if (list == null) return;
            if (!ReferenceEquals(list, hudList))
            {
                hudList = list;
                hudOriginal = list.Cast<object>().ToArray();
                hudApplied = -1;
            }
            if (mask == hudApplied) return;
            var wanted = new List<object>(hudOriginal.Length);
            foreach (var layer in hudOriginal)
            {
                string name = Str(hudNameField.GetValue(layer));
                if (name == "Vanilla: Resource Bars" && (mask & HudBars) != 0) wanted.Add(breathLayer);
                else if (name == "Vanilla: Hotbar" && (mask & HudHotbar) != 0) continue;
                else if (name == "Vanilla: Map / Minimap" && (mask & HudMinimap) != 0) continue;
                else if (name == "Vanilla: NPC / Sign Dialog" && (mask & HudTalking) != 0) continue;
                else if (name == "Vanilla: Inventory" && (mask & HudShopping) != 0) continue;
                else wanted.Add(layer);
            }
            list.Clear();
            foreach (var layer in wanted) list.Add(layer);
            // The minimap layer sets the inventory offset; without it, leave room for no minimap.
            if ((mask & HudMinimap) != 0) minimapHeight.SetValue(null, 0);
            if (hudApplied != -1 || mask != 0) log(mask == 0 ? "HUD restored" : "HUD hidden: " + mask);
            hudApplied = mask;
        }

        private static void ReadPanelRequests(object player, long now)
        {
            if (linked) { ReadLinkRequests(player, now); return; }
            var buffer = RequestBuffer;
            for (int i = 0; i < 8 && socket.Available > 0; i++)
            {
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                try
                {
                    int length = socket.ReceiveFrom(buffer, ref remote);
                    var sender = remote as IPEndPoint;
                    if (sender == null || !sender.Address.Equals(IPAddress.Loopback) || sender.Port != destination.Port)
                        continue;
                    var obj = Decode(System.Text.Encoding.UTF8.GetString(buffer, 0, length));
                    if (obj == null || !obj.ContainsKey("token") || Str(obj["token"]) != token ||
                        !obj.TryGetValue("kind", out object kind) ||
                        !obj.ContainsKey("version") || Int(obj["version"]) != 1) continue;
                    panelSeen = now;
                    HandleRequest(player, obj, Str(kind), now);
                }
                catch (Exception) { /* malformed or oversized local datagram, ignore */ }
            }
        }

        private static void HandleRequest(object player, Dictionary<string, object> obj, string kind, long now)
        {
            if (kind == "item_inspect")
            {
                SendItemDetails(player, obj);
                return;
            }
            if (kind == "hotbar_select")
            {
                SelectHotbar(player, obj);
                return;
            }
            if (kind == "inventory_move")
            {
                MoveInventoryItem(player, obj);
                return;
            }
            if (kind == "craft_list") { SendRecipes(player, obj); return; }
            if (kind == "craft") { Craft(player, obj); return; }
            if (kind == "recipe_details") { SendRecipeDetails(player, obj); return; }
            if (kind == "recipe_lookup") { RecipeLookup(player, obj); return; }
            if (kind == "item_search") { ItemSearch(obj); return; }
            if (kind == "banner_list") { SendBanners(obj); return; }
            if (kind == "banner_claim") { ClaimBanner(player, obj); return; }
            if (kind == "chest_take") { TakeFromChest(player, obj); return; }
            if (kind == "chest_store") { StoreInChest(player, obj); return; }
            if (kind == "chest_action") { ChestAction(player, obj); return; }
            if (kind == "item_action") { ItemAction(player, obj); return; }
            if (kind == "equipment_extra") { EquipmentExtra(player, obj); return; }
            if (kind == "map_tile") { SendMapTile(obj); return; }
            if (kind == "people_list") { SendPeople(obj); return; }
            if (kind == "ui_sound") { PlayUiSound(obj); return; }
            if (kind == "chat_log") { SendChatLog(obj); return; }
            if (kind == "chat_send") { SendChat(player, obj); return; }
            if (kind == "emote_list") { SendEmotes(obj); return; }
            if (kind == "emote") { Emote(player, obj); return; }
            if (kind == "bestiary_list") { SendBestiary(obj); return; }
            if (kind == "bestiary_entry") { SendBestiaryEntry(obj); return; }
            if (kind == "housing") { Housing(player, obj); return; }
            if (kind == "talk") { Talk(player, obj); return; }
            if (kind == "shop_buy") { ShopBuy(player, obj); return; }
            if (kind == "shop_sell") { ShopSell(player, obj); return; }
            if (kind == "hud")
            {
                // The panel's Hide HUD button; restore first, while the hidden parts are still known.
                if (Bool(obj["on"])) hudRequested = hudConfigured;
                else if (hudRequested != 0) { ApplyHud(0); hudRequested = hudBase = 0; }
                return;
            }
            if (kind == "pause") { SetPause(Bool(obj["on"])); nextItems = 0; return; }
            if (kind == "inventory_trash")
            {
                TrashInventoryItem(player, obj);
                return;
            }
            if (kind == "inventory_equip")
            {
                EquipInventoryItem(player, obj);
                return;
            }
            if (kind == "equipment_unequip")
            {
                UnequipItem(player, obj);
                return;
            }
            if (kind != "map_view" || !mapEnabled || mapUnsupported) return;
            string mode = Str(obj["mode"]);
            if (mode != "overview" && mode != "follow" && mode != "manual") return;
            int seq = Int(obj["seq"]);
            if (seq <= viewSequence || seq > 1000000000) return;
            viewMode = mode;
            viewSequence = seq;
            viewX = Math.Max(0, Math.Min(20000, Int(obj["centerX"])));
            viewY = Math.Max(0, Math.Min(20000, Int(obj["centerY"])));
            viewStep = Math.Max(1, Math.Min(128, Int(obj["step"])));
            if (obj.ContainsKey("cols") && obj.ContainsKey("rows"))
            {
                viewCols = Math.Max(40, Math.Min(128, Int(obj["cols"])));
                viewRows = Math.Max(40, Math.Min(128, Int(obj["rows"])));
            }
            viewActive = !obj.ContainsKey("active") || Bool(obj["active"]);
            binaryPatches = obj.TryGetValue("binaryPatches", out object binary) && Bool(binary);
            mapJob = null;
            mapFrame = null;
            nextMap = now;
        }

        private static void ResetMapView()
        {
            mapJob = null;
            mapFrame = null;
            nextMap = 0;
            viewMode = "overview";
            viewSequence = 0;
            viewStep = 2;
            viewActive = false;
            binaryPatches = false;
            nextItems = nextFullItems = 0;
            Inventory.Reset(); Equipment.Reset(); Dyes.Reset(); Misc.Reset(); MiscDyes.Reset(); Trash.Reset(); Container.Reset(); shownChest = -1; BuffNames.Clear();
        }

        private static void SendPacket(object payload)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Encode(payload));
            if (linked) { SendLine(bytes); return; }
            if (bytes.Length <= 60000 && socket != null) socket.SendTo(bytes, destination);
        }

        private static void WritePatchInt(ref int offset, int value)
        {
            patchPacket[offset++] = (byte)value;
            patchPacket[offset++] = (byte)(value >> 8);
            patchPacket[offset++] = (byte)(value >> 16);
            patchPacket[offset++] = (byte)(value >> 24);
        }

        private static void SendPatch(MapJob job)
        {
            var frame = job.Frame;
            if (!binaryPatches || linked)
            {
                SendPacket(new { version = 1, kind = "map_patch", token, width = job.Width, height = job.Height,
                    pixels = Convert.ToBase64String(job.Pixels), patchX = job.X, patchY = job.Y,
                    seq = frame.Sequence, generation = frame.Generation, patchIndex = frame.PatchIndex });
                return;
            }
            int offset = patchHeaderSize - 7 * sizeof(int);
            WritePatchInt(ref offset, frame.Sequence);
            WritePatchInt(ref offset, frame.Generation);
            WritePatchInt(ref offset, frame.PatchIndex);
            WritePatchInt(ref offset, job.X);
            WritePatchInt(ref offset, job.Y);
            WritePatchInt(ref offset, job.Width);
            WritePatchInt(ref offset, job.Height);
            Buffer.BlockCopy(job.Pixels, 0, patchPacket, offset, job.Pixels.Length);
            socket.SendTo(patchPacket, 0, offset + job.Pixels.Length, SocketFlags.None, destination);
        }

        // A follow frame is aligned to the detail patch grid when the sample
        // spacing is integral. Manual pans and world edges retain exact positions.
        private static int AlignOrigin(int origin, int limit, int span, int pixels)
        {
            if (pixels <= 0 || span % pixels != 0) return origin;
            int grid = PatchSize * (span / pixels);
            return Math.Max(0, Math.Min(limit, ((origin + grid/2) / grid) * grid));
        }

        private static int[] SampleCoordinates(int origin, int span, int count)
        {
            var values = new int[count];
            for (int i=0; i<count; i++) values[i] = origin + (int)((2L*i+1)*span/(2L*count));
            return values;
        }

        // Reuse only exact, complete patches from the immediately preceding
        // viewport, with a bounded lifetime. Never reuse near-player patches:
        // exploration and lighting may have changed there.
        private static int ReusePatches(MapFrame old, MapFrame frame, long now, int px, int py)
        {
            if (old == null || !ReferenceEquals(old.Map, frame.Map) || old.LastPatches == null ||
                old.SampledAt == null || old.SpanX != frame.SpanX || old.SpanY != frame.SpanY ||
                old.DetailW != frame.DetailW || old.DetailH != frame.DetailH ||
                frame.SpanX % frame.DetailW != 0 || frame.SpanY % frame.DetailH != 0) return 0;
            int gx = PatchSize * (frame.SpanX / frame.DetailW), gy = PatchSize * (frame.SpanY / frame.DetailH);
            int dx = frame.Left-old.Left, dy = frame.Top-old.Top;
            if (dx % gx != 0 || dy % gy != 0) return 0;
            int cols = (frame.DetailW+PatchSize-1)/PatchSize, rows = (frame.DetailH+PatchSize-1)/PatchSize;
            int focusX = (px-frame.Left)/gx, focusY = (py-frame.Top)/gy, reused = 0;
            for (int i=0; i<frame.Patches.Count; i++)
            {
                int n=frame.Patches[i], x=n%cols, y=n/cols;
                if (Math.Abs(x-focusX)<=1 && Math.Abs(y-focusY)<=1) continue;
                int ox=x+dx/gx, oy=y+dy/gy;
                if (ox<0 || oy<0 || ox>=cols || oy>=rows) continue;
                // Edge patches may have a different width/height even on the same grid.
                if (Math.Min(PatchSize,frame.DetailW-x*PatchSize)!=Math.Min(PatchSize,old.DetailW-ox*PatchSize) ||
                    Math.Min(PatchSize,frame.DetailH-y*PatchSize)!=Math.Min(PatchSize,old.DetailH-oy*PatchSize)) continue;
                int previous=old.Patches.IndexOf(oy*cols+ox);
                if (previous<0 || old.LastPatches[previous]==null || now-old.SampledAt[previous]>15000) continue;
                frame.LastPatches[i]=old.LastPatches[previous];
                frame.SampledAt[i]=old.SampledAt[previous]; // do not extend stale data lifetime
                reused++;
            }
            return reused;
        }

        // Town NPC heads and boss icons, chosen the way the game's own map chooses them.
        private static long nextMapNpcs;
        private static MethodInfo townHead, bossHead, mapTownieVisible;
        private static bool mapNpcsUnsupported;

        private static void SendMapNpcs()
        {
            if (mapNpcsUnsupported) return;
            try
            {
                var npcs = Static("npc") as Array;
                if (npcs == null || npcs.Length == 0) return;
                var npcType = npcs.GetValue(0).GetType();
                if (bossHead == null)
                {
                    var game = npcType.Assembly;
                    townHead = game.GetType("Terraria.GameContent.TownNPCProfiles")?.GetMethod("GetHeadIndexSafe", Flags, null, new[] { npcType }, null);
                    bossHead = npcType.GetMethod("GetBossHeadTextureIndex", Flags, null, Type.EmptyTypes, null);
                    mapTownieVisible = main.GetMethod("DrawNPCMapIcon_CanBeSeen_Townie", Flags, null, new[] { npcType }, null);
                    if (townHead == null || bossHead == null) throw new MissingMemberException("NPC map head routines");
                }
                var list = new List<object>();
                var seenBosses = new HashSet<int>();
                int limit = Math.Min(npcs.Length, Int(Static("maxNPCs")) > 0 ? Int(Static("maxNPCs")) : npcs.Length);
                for (int i = 0; i < limit && list.Count < 80; i++)
                {
                    var npc = npcs.GetValue(i);
                    if (!Bool(Read(npc, "active"))) continue;
                    var center = Read(npc, "Center");
                    int x = (int)(Convert.ToSingle(Read(center, "X")) / 16f), y = (int)(Convert.ToSingle(Read(center, "Y")) / 16f);
                    if (Bool(Read(npc, "townNPC")) && (mapTownieVisible == null || Bool(mapTownieVisible.Invoke(null, new[] { npc }))))
                    {
                        int head = Int(townHead.Invoke(null, new[] { npc }));
                        if (head > 0) list.Add(new { kind = "town", head, x, y, name = Str(Read(npc, "GivenOrTypeName")) });
                    }
                    int boss = Int(bossHead.Invoke(npc, null));
                    if (boss < 0) continue;
                    // Worm segments share one health pool through realLife.
                    int owner = Int(Read(npc, "realLife"));
                    var healthNpc = owner >= 0 && owner < npcs.Length ? npcs.GetValue(owner) : npc;
                    if (!seenBosses.Add(owner >= 0 ? owner : i)) continue;
                    list.Add(new { kind = "boss", head = boss, x, y, name = Str(Read(healthNpc, "FullName")),
                        life = Int(Read(healthNpc, "life")), lifeMax = Int(Read(healthNpc, "lifeMax")) });
                }
                // The world spawn, your bed and where you last died, as on the game's map.
                list.Add(new { kind = "spawn", head = 0, x = Int(Static("spawnTileX")), y = Int(Static("spawnTileY")), name = "World spawn" });
                var me = Static("LocalPlayer");
                if (me != null)
                {
                    int bedX = Int(Read(me, "SpawnX")), bedY = Int(Read(me, "SpawnY"));
                    if (bedX >= 0 && bedY >= 0) list.Add(new { kind = "bed", head = 0, x = bedX, y = bedY, name = "Your bed" });
                    var death = Read(me, "lastDeathPostion");
                    if (Bool(Read(me, "showLastDeath")) && death != null)
                        list.Add(new { kind = "death", head = 0, x = (int)(Convert.ToSingle(Read(death, "X")) / 16f),
                            y = (int)(Convert.ToSingle(Read(death, "Y")) / 16f), name = "Last death" });
                }
                SendPacket(new { version = 1, kind = "map_npcs", token, npcs = list });
            }
            catch (Exception ex)
            {
                mapNpcsUnsupported = true;
                log("Map NPC icons disabled: " + (ex.InnerException ?? ex).Message);
            }
        }

        // Long-press on the panel map: the explored tile's map legend name, as the game's map hover shows it.
        private static MethodInfo mapLegendName;
        private static void SendMapTile(Dictionary<string, object> request)
        {
            int id = Int(request["requestId"]), x = Int(request["x"]), y = Int(request["y"]);
            if (id <= 0) return;
            var map = Static("Map");
            string name = "";
            bool explored = false;
            if (map != null && x >= 0 && y >= 0 && x < Int(Static("maxTilesX")) && y < Int(Static("maxTilesY")))
            {
                if (mapLegendName == null)
                    mapLegendName = main.Assembly.GetType("Terraria.Lang")?.GetMethod("GetMapObjectName", Flags, null, new[] { typeof(int) }, null);
                var indexer = map.GetType().GetProperties(Flags).FirstOrDefault(p => p.GetIndexParameters().Length == 2);
                var tile = indexer?.GetValue(map, new object[] { x, y });
                explored = Int(Read(tile, "Light")) > 0;
                int type = Int(Read(tile, "Type"));
                if (explored && type > 0 && mapLegendName != null) name = Str(mapLegendName.Invoke(null, new object[] { type }));
                // The game's map legend names only objects; for plain blocks, walls and liquids
                // fall back to the explored tile itself, named after the item that places it.
                if (explored && name == "") name = LiveTileName(x, y);
            }
            SendPacket(new { version = 1, kind = "map_tile", token, requestId = id, x, y, explored, name });
        }

        private static Dictionary<int, string> tileNames, wallNames;
        private static readonly string[] LiquidNames = { "Water", "Lava", "Honey", "Shimmer" };

        private static string LiveTileName(int x, int y)
        {
            var tiles = Static("tile") as Array;
            var tile = tiles?.GetValue(x, y);
            if (tile == null) return "";
            if (tileNames == null)
            {
                tileNames = new Dictionary<int, string>(); wallNames = new Dictionary<int, string>();
                var samples = main.Assembly.GetType("Terraria.ID.ContentSamples")?.GetField("ItemsByType", Flags)?.GetValue(null) as IDictionary;
                if (samples != null)
                    foreach (DictionaryEntry entry in samples)
                    {
                        string itemName = Str(Read(entry.Value, "Name"));
                        if (itemName == "") continue;
                        // Grass and herbs are placed by seeds: "Grass Seeds" names the Grass tile.
                        if (itemName.EndsWith(" Seeds")) itemName = itemName.Substring(0, itemName.Length - 6);
                        int createTile = Int(Read(entry.Value, "createTile")), createWall = Int(Read(entry.Value, "createWall"));
                        int itemType = Convert.ToInt32(entry.Key);
                        if (createTile >= 0 && (!tileNames.ContainsKey(createTile) || itemType < tileOwners[createTile]))
                        { tileNames[createTile] = itemName; tileOwners[createTile] = itemType; }
                        if (createWall > 0 && (!wallNames.ContainsKey(createWall) || itemType < wallOwners[createWall]))
                        { wallNames[createWall] = itemName; wallOwners[createWall] = itemType; }
                    }
            }
            var active = tile.GetType().GetMethod("active", Flags, null, Type.EmptyTypes, null);
            if (active != null && Bool(active.Invoke(tile, null)) && tileNames.TryGetValue(Int(Read(tile, "type")), out string block))
                return block;
            if (Int(Read(tile, "liquid")) > 0)
            {
                var liquidType = tile.GetType().GetMethod("liquidType", Flags, null, Type.EmptyTypes, null);
                int liquid = liquidType == null ? 0 : Int(liquidType.Invoke(tile, null));
                if (liquid >= 0 && liquid < LiquidNames.Length) return LiquidNames[liquid];
            }
            if (wallNames.TryGetValue(Int(Read(tile, "wall")), out string wall)) return wall;
            return y < Convert.ToDouble(Static("worldSurface")) ? "Sky" : "";
        }
        private static readonly Dictionary<int, int> tileOwners = new Dictionary<int, int>(), wallOwners = new Dictionary<int, int>();

        private static void TrySendMap(int px, int py, long now)
        {
            if (!mapEnabled || mapUnsupported) return;
            try
            {
                if (!viewActive || now < nextMap) return;
                var map = Static("Map");
                if (map == null) return;
                int worldWidth = Int(Static("maxTilesX")), worldHeight = Int(Static("maxTilesY"));
                if (worldWidth <= 0 || worldHeight <= 0) return;
                mapPlayerX = px; mapPlayerY = py;
                // Marker is independent of the map artwork.
                SendPacket(new { version = 1, kind = "map_pos", token, playerX = px, playerY = py });
                if (now >= nextMapNpcs) { nextMapNpcs = now + 1000; SendMapNpcs(); }
                if (mapPixel == null) mapPixel = MakeMapReader(map.GetType());
                if (mapFrame != null && !ReferenceEquals(mapFrame.Map, map)) { mapFrame = null; mapJob = null; }
                int overviewStep = Math.Max((worldWidth + viewCols - 1) / viewCols,
                    (worldHeight + viewRows - 1) / viewRows);
                int step = viewMode == "overview" ? overviewStep : Math.Min(overviewStep, Math.Max(1, viewStep));
                int spanX = viewMode == "overview" ? worldWidth : Math.Min(worldWidth, viewCols * step);
                int spanY = viewMode == "overview" ? worldHeight : Math.Min(worldHeight, viewRows * step);
                int cx = viewMode == "follow" ? px : viewX;
                int cy = viewMode == "follow" ? py : viewY;
                int left = viewMode == "overview" ? 0 : Math.Max(0, Math.Min(worldWidth - spanX, cx - spanX / 2));
                int top = viewMode == "overview" ? 0 : Math.Max(0, Math.Min(worldHeight - spanY, cy - spanY / 2));
                int detailStep = Math.Max(1, Math.Max((spanX + viewCols * 4 - 1) / (viewCols * 4),
                    (spanY + viewRows * 4 - 1) / (viewRows * 4)));
                int detailW=(spanX+detailStep-1)/detailStep, detailH=(spanY+detailStep-1)/detailStep;
                if (viewMode=="follow")
                {
                    left=AlignOrigin(left,worldWidth-spanX,spanX,detailW);
                    top=AlignOrigin(top,worldHeight-spanY,spanY,detailH);
                }
                MapFrame previousFrame=null;
                // Keep the frame still while the player is within its central half.
                // This lets high-resolution detail finish without restarting each step.
                if (mapFrame != null && viewMode == "follow" &&
                    (px < mapFrame.Left + spanX / 4 || px > mapFrame.Left + spanX * 3 / 4 ||
                     py < mapFrame.Top + spanY / 4 || py > mapFrame.Top + spanY * 3 / 4) &&
                    (left != mapFrame.Left || top != mapFrame.Top))
                { previousFrame=mapFrame; mapFrame = null; mapJob = null; }
                if (mapFrame == null)
                {
                    var frame = new MapFrame { Map = map, Width = Math.Min(viewCols, (spanX + step - 1) / step),
                        Height = Math.Min(viewRows, (spanY + step - 1) / step),
                        DetailW = (spanX + detailStep - 1) / detailStep, DetailH = (spanY + detailStep - 1) / detailStep,
                        Step = step, Left = left, Top = top, SpanX = spanX, SpanY = spanY,
                        WorldWidth = worldWidth, WorldHeight = worldHeight, Mode = viewMode,
                        Sequence = viewSequence, Generation = ++generation, Started = now };
                    int cols = (frame.DetailW + PatchSize - 1) / PatchSize;
                    int rows = (frame.DetailH + PatchSize - 1) / PatchSize;
                    // Refine from the player (or viewport center) outward.
                    double focusX = Math.Max(0, Math.Min(frame.DetailW, (px - left) * (double)frame.DetailW / spanX));
                    double focusY = Math.Max(0, Math.Min(frame.DetailH, (py - top) * (double)frame.DetailH / spanY));
                    if (viewMode == "manual") { focusX = frame.DetailW / 2.0; focusY = frame.DetailH / 2.0; }
                    frame.Patches = Enumerable.Range(0, cols * rows).OrderBy(n =>
                    {
                        double dx = (n % cols + 0.5) * PatchSize - focusX, dy = (n / cols + 0.5) * PatchSize - focusY;
                        return dx*dx + dy*dy;
                    }).ToList();
                    frame.Queue = frame.Patches.ToArray();
                    frame.LastPatches = new byte[frame.Patches.Count][];
                    frame.SampledAt = new long[frame.Patches.Count];
                    frame.PreviewXs=SampleCoordinates(left,spanX,frame.Width);
                    frame.PreviewYs=SampleCoordinates(top,spanY,frame.Height);
                    frame.DetailXs=SampleCoordinates(left,spanX,frame.DetailW);
                    frame.DetailYs=SampleCoordinates(top,spanY,frame.DetailH);
                    ReusePatches(previousFrame,frame,now,px,py);
                    mapFrame = frame;
                }
                ScheduleMapJob(now);
            }
            catch (Exception ex) { MapFailure(ex, now); }
        }

        private static void ScheduleMapJob(long now)
        {
            var f = mapFrame;
            if (f == null || mapJob != null || !viewActive) return;
            if (f.PreviewSent && f.QueueIndex >= f.Queue.Length)
            {
                if (now < f.RefreshAt) return;
                // Keep the existing detailed canvas. Refresh only the region near the
                // player, with an occasional full sweep for distant changes and UDP loss.
                bool full = now >= f.FullRefreshAt;
                f.ForceSend = full;
                if (full)
                {
                    f.Queue = f.Patches.ToArray();
                    f.FullRefreshAt = now + 30000;
                }
                else if (f.Mode == "follow")
                {
                    int columns = (f.DetailW + PatchSize - 1) / PatchSize;
                    int rows = (f.DetailH + PatchSize - 1) / PatchSize;
                    int focusColumn = Math.Max(0, Math.Min(columns-1, (int)((mapPlayerX-f.Left)*(double)f.DetailW/f.SpanX)/PatchSize));
                    int focusRow = Math.Max(0, Math.Min(rows-1, (int)((mapPlayerY-f.Top)*(double)f.DetailH/f.SpanY)/PatchSize));
                    f.Queue = f.Patches.Where(n => Math.Abs(n % columns-focusColumn)<=1 && Math.Abs(n / columns-focusRow)<=1).ToArray();
                }
                else { f.RefreshAt = f.FullRefreshAt; return; }
                f.QueueIndex = 0;
                f.Refreshing = true;
            }
            if (!f.PreviewSent)
            {
                mapJob = new MapJob { Frame = f, Preview = true, Width = f.Width, Height = f.Height,
                    Pixels = new byte[f.Width * f.Height * 3] };
                return;
            }
            if (f.QueueIndex >= f.Queue.Length) return;
            int cols = (f.DetailW + PatchSize - 1) / PatchSize;
            int n = f.Queue[f.QueueIndex++];
            f.PatchIndex = f.Patches.IndexOf(n);
            int x = (n % cols) * PatchSize, y = (n / cols) * PatchSize;
            int w = Math.Min(PatchSize, f.DetailW - x), h = Math.Min(PatchSize, f.DetailH - y);
            var cached = !f.Refreshing && f.LastPatches != null && f.SampledAt != null &&
                now-f.SampledAt[f.PatchIndex]<=15000 ? f.LastPatches[f.PatchIndex] : null;
            mapJob = new MapJob { Frame = f, X = x, Y = y, Width = w, Height = h,
                Pixels = cached ?? new byte[w*h*3], Index = cached == null ? 0 : w*h, Reused = cached != null };
        }

        private static void MapFailure(Exception ex, long now)
        {
            log("Map snapshot failed (inventory unaffected): " + ex);
            mapJob = null;
            mapFrame = null;
            nextMap = now + 10000;
            if (ex is MissingMethodException || ex is MissingMemberException) mapUnsupported = true;
        }

        private static bool EqualPixels(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static int Sample(MapFrame f, int x, int y)
        {
            if (x < f.Left || y < f.Top || x >= f.Left + f.SpanX || y >= f.Top + f.SpanY) return 0;
            return mapPixel(f.Map, x, y);
        }

        // Scan in small bounded batches, publishing preview then detail patches.
        private static void PumpMap(long now)
        {
            var job = mapJob;
            if (job == null) return;
            var f = job.Frame;
            try
            {
                if (Bool(Static("gameMenu")) || Int(Static("netMode")) != 0 ||
                    !ReferenceEquals(f.Map, Static("Map"))) { ResetMapView(); return; }
                long start = Stopwatch.GetTimestamp();
                long budget = Math.Max(1, Stopwatch.Frequency * 8 / 10000);
                int end = Math.Min(job.Width * job.Height, job.Index + 512);
                int fullW = job.Preview ? f.Width : f.DetailW, fullH = job.Preview ? f.Height : f.DetailH;
                int q = Math.Min(f.SpanX / fullW, f.SpanY / fullH) / 4;
                int[] xs=job.Preview?f.PreviewXs:f.DetailXs, ys=job.Preview?f.PreviewYs:f.DetailYs;
                int column = job.Index % job.Width, row = job.Index / job.Width;
                int wy = row < job.Height ? ys[job.Y + row] : 0;
                while (job.Index < end)
                {
                    int wx = xs[job.X + column];
                    // Every precomputed center is inside the viewport. Only the
                    // optional displaced probes below need the bounds check.
                    int rgb = mapPixel(f.Map, wx, wy);
                    if (rgb == 0 && q >= 4)
                    {
                        rgb = Sample(f, wx-q, wy-q);
                        if (rgb == 0) rgb = Sample(f, wx+q, wy-q);
                        if (rgb == 0) rgb = Sample(f, wx-q, wy+q);
                        if (rgb == 0) rgb = Sample(f, wx+q, wy+q);
                    }
                    int offset = job.Index * 3;
                    job.Pixels[offset] = (byte)(rgb >> 16);
                    job.Pixels[offset+1] = (byte)(rgb >> 8);
                    job.Pixels[offset+2] = (byte)rgb;
                    job.Index++;
                    if (++column == job.Width && job.Index < end)
                    {
                        column = 0;
                        wy = ys[job.Y + ++row];
                    }
                    if (job.Index % 16 == 0 && Stopwatch.GetTimestamp() - start >= budget) break;
                }
                if (job.Index < job.Width * job.Height) return;
                if (job.Preview)
                {
                    SendPacket(new { version = 1, kind = "map", token, width = job.Width, height = job.Height,
                        pixels = Convert.ToBase64String(job.Pixels), x = (mapPlayerX-f.Left)*(double)f.Width/f.SpanX,
                        y = (mapPlayerY-f.Top)*(double)f.Height/f.SpanY, originX = f.Left, originY = f.Top,
                        step = f.Step, spanX = f.SpanX, spanY = f.SpanY, detailWidth = f.DetailW, detailHeight = f.DetailH,
                        worldWidth = f.WorldWidth, worldHeight = f.WorldHeight, playerX = mapPlayerX,
                        playerY = mapPlayerY, seq = f.Sequence, mode = f.Mode, generation = f.Generation,
                        patchCount = f.Patches.Count });
                    f.PreviewSent = true;
                    if (!firstMap)
                    {
                        firstMap = true;
                        log("First explored map sent; preview " + f.Width + "x" + f.Height +
                            ", detail " + f.DetailW + "x" + f.DetailH + ", mode " + f.Mode);
                    }
                }
                else
                {
                    if (job.Reused) reusedPatches++;
                    else { sampledPatches++; f.SampledAt[f.PatchIndex]=now; }
                    var previous = f.LastPatches[f.PatchIndex];
                    if (f.ForceSend || previous == null || !EqualPixels(previous, job.Pixels))
                    {
                        SendPatch(job);
                        f.LastPatches[f.PatchIndex] = job.Pixels;
                    }
                    if (f.QueueIndex >= f.Queue.Length)
                    {
                        if (!f.Refreshing) f.FullRefreshAt = now + 30000;
                        f.RefreshAt = now + (f.Mode == "follow" ? 4000 : 30000);
                    }
                }
                mapJob = null;
                // Continue on the next game update, never scan another batch in this one.
                ScheduleMapJob(now);
            }
            catch (Exception ex) { MapFailure(ex, now); }
        }

        public static void AfterUpdate()
        {
            long now = Clock.ElapsedMilliseconds;
            if (main == null || (destination == null && !linked)) return;
            if (linked && !ServeLink(now)) return;
            if (mapJob != null)
            {
                long t = profile ? Stopwatch.GetTimestamp() : 0;
                PumpMap(now);
                if (profile) { mapTicks += Stopwatch.GetTimestamp()-t; mapCalls++; }
            }
            InterceptInventoryButton();
            // Conversations open and close between state packets; follow them every frame.
            if ((hudBase & HudDialog) != 0) ApplyHud(hudBase);
            if (now < next) return;
            next = now + 250;
            long started = profile ? Stopwatch.GetTimestamp() : 0;
            try
            {
                if (Bool(Static("gameMenu")) || Int(Static("netMode")) != 0) { hudBase = 0; ApplyHud(0); ResetMapView(); if (linked) SendIdle(); return; }
                var player = Static("LocalPlayer");
                if (player == null)
                {
                    var players = Static("player") as Array;
                    int index = Int(Static("myPlayer"));
                    if (players == null || index < 0 || index >= players.Length) return;
                    player = players.GetValue(index);
                }
                if (!Bool(Read(player, "active"))) return;
                var buffs = Buffs(player);
                var payload = new Dictionary<string, object> {
                    {"version",1}, {"kind","state"}, {"token",token}, {"player",Str(Read(player,"name"))},
                    {"world",Str(Static("worldName"))}, {"worldId",WorldId()}, {"health",Int(Read(player,"statLife"))},
                    {"maxHealth",Int(Read(player,"statLifeMax2"))}, {"mana",Int(Read(player,"statMana"))},
                    {"maxMana",Int(Read(player,"statManaMax2"))}, {"defense",Int(Read(player,"statDefense"))},
                    {"selected",Int(Read(player,"selectedItem"))}, {"hotbarControl",selectHotbar!=null}, {"inventoryControl",turnToAir!=null}, {"equipControl",equipControl}, {"trashControl",trashField!=null}, {"hudControl",hudConfigured != 0}, {"hudHidden",hudRequested != 0}, {"chestControl",chestControl}, {"craftControl",craftControl}, {"bannerControl",claimableBanners != null}, {"chatControl",chatControl}, {"emoteControl",emoteMenu != null && playerEmote != null}, {"bestiaryControl",!bestiaryUnsupported && Static("BestiaryDB") != null}, {"itemActions",itemActions.ToArray()}, {"paused",Bool(Static("ingameOptionsWindow"))}, {"pauseControl",optionsOpen != null && optionsClose != null}, {"info",SafeInfoReadings(player)}, {"chestId",chestControl ? Int(Read(player,"chest")) : -1}, {"dead",Bool(Read(player,"dead"))}, {"buffDetails",buffs}, {"buffs",buffs.Select(buff => buff.name).ToArray()}
                };
                var center = Read(player, "Center");
                int tileX = 0, tileY = 0;
                if (center != null)
                {
                    tileX = (int)(Convert.ToSingle(Read(center,"X")) / 16f);
                    tileY = (int)(Convert.ToSingle(Read(center,"Y")) / 16f);
                    payload["tileX"] = tileX;
                    payload["tileY"] = tileY;
                }
                var time = Static("time");
                if (time != null)
                {
                    double minutes = (Convert.ToDouble(time) / 60.0 + (Bool(Static("dayTime")) ? 270 : 1170)) % 1440;
                    payload["clockMinutes"] = (int)minutes;
                }
                if (now >= nextItems)
                {
                    nextItems = now + 750;
                    bool full = now >= nextFullItems;
                    var animations = Static("itemAnimations") as Array;
                    Inventory.Write(payload, "inventory", Read(player,"inventory") as Array, animations, full,
                        equipControl ? Equippable : (Func<object, bool>)null, int.MaxValue, UseKind);
                    Equipment.Write(payload, "equipment", Read(player,"armor") as Array, animations, full);
                    Dyes.Write(payload, "dyes", Read(player,"dye") as Array, animations, full);
                    if (linked)
                    {
                        Misc.Write(payload, "misc", Read(player,"miscEquips") as Array, animations, full);
                        MiscDyes.Write(payload, "miscDyes", Read(player,"miscDyes") as Array, animations, full);
                    }
                    if (trashField != null)
                        Trash.Write(payload, "trash", new[] { trashField.GetValue(player) }, animations, full);
                    WriteContainer(player, payload, animations, full);
                    WriteEquipmentExtras(player, payload);
                    if (full) nextFullItems = now + 3000;
                }
                // Conversations change with every button, so they go in each state packet.
                WriteTown(player, payload);
                payload["env"] = Surroundings(player);
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Encode(payload));
                if (linked || bytes.Length <= 60000)
                {
                    if (linked) SendLine(bytes);
                    else
                    {
                        if (socket == null) socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                        socket.SendTo(bytes, destination);
                    }
                    if (!first) { first = true; log("First state packet sent"); }
                    ReadPanelRequests(player, now);
                    hudBase = now - panelSeen < 5000 ? hudRequested : 0;
                    ApplyHud(hudBase);
                    // A pause from the panel never outlives the panel.
                    if (pausedByPanel && now - panelSeen >= 5000) SetPause(false);
                    TrySendMap(tileX, tileY, now);
                }
            }
            catch (Exception ex)
            {
                log("Snapshot failed: " + ex);
                next = now + 10000;
            }
            finally
            {
                if (profile)
                {
                    stateTicks += Stopwatch.GetTimestamp()-started; stateCalls++;
                    if (now >= nextProfile)
                    {
                        double ms = 1000.0 / Stopwatch.Frequency;
                        log(string.Format("Profile: state {0:F3} ms/call ({1}), map {2:F3} ms/update ({3}); total work {4:F1} ms",
                            stateTicks*ms/Math.Max(1,stateCalls), stateCalls, mapTicks*ms/Math.Max(1,mapCalls), mapCalls, (stateTicks+mapTicks)*ms));
                        log(string.Format("Profile: map patches sampled {0}, reused {1}",sampledPatches,reusedPatches));
                        nextProfile = now+15000; stateTicks=mapTicks=stateCalls=mapCalls=sampledPatches=reusedPatches=0;
                    }
                }
            }
        }
    }
}
