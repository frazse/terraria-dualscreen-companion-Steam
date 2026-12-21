using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Web.Script.Serialization;
using HarmonyLib;

namespace TerrariaDSVanilla
{
    internal static class Program
    {
        private static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly object LogLock = new object();
        internal static void Log(string value)
        {
            try { lock (LogLock) File.AppendAllText(Path.Combine(Root, "TerrariaDS.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + value + Environment.NewLine); }
            catch { }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--self-test") return Telemetry.MapSelfTest();
            try
            {
                Directory.SetCurrentDirectory(Root);
                try { File.WriteAllText(Path.Combine(Root, "TerrariaDS.log"), ""); } catch { }
                Log("Vanilla launcher; CLR " + Environment.Version + "; process bits " + IntPtr.Size * 8);
                var game = Assembly.LoadFrom(Path.Combine(Root, "Terraria.exe"));
                Log("Game assembly: " + game.FullName);
                if (Telemetry.Configure())
                {
                    // Let the game register its own embedded-assembly resolver first.
                    // Retry patching from a worker until the game types can be resolved.
                    var worker = new Thread(() => Install(game)) { IsBackground = true, Name = "TerrariaDS setup" };
                    worker.Start();
                }
                else Log("No companion session; launching without telemetry.");
                var entry = game.EntryPoint;
                if (entry == null) throw new InvalidOperationException("Game entry point missing");
                Log("Calling original game entry point: " + entry.DeclaringType.FullName + "." + entry.Name);
                object result = entry.Invoke(null, entry.GetParameters().Length == 0 ? null : new object[] { args });
                return result is int ? (int)result : 0;
            }
            catch (Exception ex) { Log("Launcher failed: " + ex); return 1; }
        }

        private static void Install(Assembly game)
        {
            Exception last = null;
            for (int i = 0; i < 60; i++)
            {
                Thread.Sleep(1000);
                try
                {
                    var main = game.GetType("Terraria.Main", true);
                    var method = main.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .FirstOrDefault(m => m.DeclaringType == main && m.Name == "Update" &&
                            m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "GameTime");
                    if (method == null) throw new MissingMethodException("Terraria.Main.Update(GameTime)");
                    // Wait until Main.instance exists, to avoid racing assembly initialization.
                    if (Telemetry.Read(main, null, "instance") == null) continue;
                    Telemetry.Bind(game, main);
                    Patch(method);
                    Log("Installed read-only update hook: " + method);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (i == 0) Log("Waiting for game runtime: " + ex.Message);
                }
            }
            Log("Could not install telemetry hook: " + last);
        }

        private static void Patch(MethodInfo method)
        {
            var harmony = new Harmony("io.github.frazse.terrariads.vanilla");
            harmony.Patch(method, postfix: new HarmonyMethod(typeof(Telemetry).GetMethod("AfterUpdate")));
        }
    }

    public static class Telemetry
    {
        private static readonly BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
        private static readonly Dictionary<Type, Dictionary<string, MemberInfo>> Members =
            new Dictionary<Type, Dictionary<string, MemberInfo>>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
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
        private static readonly SlotSnapshot Equipment = new SlotSnapshot();
        private static readonly SlotSnapshot Dyes = new SlotSnapshot();
        private static readonly Dictionary<int, string> BuffNames = new Dictionary<int, string>();
        private static readonly byte[] RequestBuffer = new byte[1024];
        private const int MapWidth = 120, MapHeight = 100, DetailWidth = 480, DetailHeight = 400, PatchSize = 32;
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
                port < 1024 || port > 65535) return false;
            destination = new IPEndPoint(IPAddress.Loopback, port);
            byte[] session = System.Text.Encoding.UTF8.GetBytes(token);
            patchHeaderSize = 4 + session.Length + 7 * sizeof(int);
            patchPacket = new byte[patchHeaderSize + PatchSize * PatchSize * 3];
            patchPacket[0] = (byte)'T'; patchPacket[1] = (byte)'D';
            patchPacket[2] = (byte)'P'; patchPacket[3] = 1;
            Buffer.BlockCopy(session, 0, patchPacket, 4, session.Length);
            mapEnabled = Environment.GetEnvironmentVariable("TERRARIADS_MAP") != "0";
            profile = Environment.GetEnvironmentVariable("TERRARIADS_PROFILE") == "1";
            return true;
        }

        internal static void Bind(Assembly game, Type type)
        {
            main = type;
            lang = game.GetType("Terraria.Lang");
            mapHelper = game.GetType("Terraria.Map.MapHelper");
            if (lang != null) buffName = lang.GetMethod("GetBuffName", Flags, null, new[] { typeof(int) }, null);
        }

        internal static object Read(Type type, object target, string name)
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
            var field = member as FieldInfo;
            if (field != null) return field.GetValue(target);
            var prop = member as PropertyInfo;
            return prop == null ? null : prop.GetValue(target, null);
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
                public int Type, Stack, Rare;
                public string Name;
                public bool Favorite;

                public bool Matches(Slot other) => Type == other.Type && Stack == other.Stack &&
                    Rare == other.Rare && Name == other.Name && Favorite == other.Favorite;
            }

            private Slot[] slots = new Slot[0];

            public void Reset() { slots = new Slot[0]; }

            public void Write(Dictionary<string, object> payload, string key, Array items, Array animations, bool full)
            {
                int count = items?.Length ?? 0;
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
                    if (!slot.Matches(slots[i])) changed = true;
                    slots[i] = slot;
                }
                if (!full && !changed) return;
                var result = new List<object>(count);
                for (int i = 0; i < count; i++)
                {
                    var item = slots[i];
                    if (item.Type > 0) result.Add(new { slot = i, type = item.Type, stack = item.Stack,
                        name = item.Name, rare = item.Rare, favorite = item.Favorite, frames = AnimationFrames(animations, item.Type) });
                }
                payload[key] = result;
            }
        }

        private sealed class Buff { public int type; public string name; }

        private static List<Buff> Buffs(object player)
        {
            var active = Read(player, "buffType") as int[];
            var result = new List<Buff>();
            if (active == null) return result;
            foreach (int id in active)
            {
                if (id <= 0) continue;
                if (!BuffNames.TryGetValue(id, out string name))
                {
                    name = buffName == null ? "Buff " + id : Str(buffName.Invoke(null, new object[] { id }));
                    BuffNames[id] = name;
                }
                result.Add(new Buff { type = id, name = name });
            }
            return result;
        }

        // Resolve the game's own explored-map accessor and color converter once.
        // Compiled expressions avoid boxing and reflection per tile.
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
                        Program.Log("Map color accessor: " + type.FullName + "." + method);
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
                    Program.Log("Map color accessor: " + type.FullName + "." + palette.Name +
                        " (palette fallback; paint not reproduced)");
                    break;
                }
            }
            if (getColor == null)
            {
                // Capture signatures once to make a later version-specific fix possible.
                foreach (var type in types)
                {
                    Program.Log("Map type: " + type.FullName);
                    foreach (var m in type.GetMethods(Flags).Where(m => m.Name.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0))
                        Program.Log("Map method: " + m);
                    foreach (var f in type.GetFields(Flags).Where(f => f.Name.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0))
                        Program.Log("Map field: " + f);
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

        private static void SendItemDetails(object player, Dictionary<string, object> request)
        {
            string container = Str(request["container"]);
            if (container != "inventory" && container != "armor" && container != "dye") return;
            int id = Int(request["requestId"]), index = Int(request["slot"]), type = Int(request["type"]);
            string name = Str(request["name"]);
            var slots = Read(player, container) as Array;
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
            SendPacket(new { version = 1, kind = "item_details", token, requestId = id, lines,
                damage = Int(Read(item, "damage")), defense = Int(Read(item, "defense")),
                mana = Int(Read(item, "mana")),
                healLife = Int(Read(item, "healLife")), healMana = Int(Read(item, "healMana")),
                pick = Int(Read(item, "pick")), axe = Int(Read(item, "axe")) * 5, hammer = Int(Read(item, "hammer")),
                accessory = Bool(Read(item, "accessory")), material = Bool(Read(item, "material")),
                consumable = Bool(Read(item, "consumable")) });
        }

        // A request changes only the companion's map viewport, never the game or its camera.
        private static void ReadPanelRequests(object player, long now)
        {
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
                    var obj = Json.Deserialize<Dictionary<string, object>>(System.Text.Encoding.UTF8.GetString(buffer, 0, length));
                    if (obj == null || !obj.ContainsKey("token") || Str(obj["token"]) != token ||
                        !obj.TryGetValue("kind", out object kind) ||
                        !obj.ContainsKey("version") || Int(obj["version"]) != 1) continue;
                    if (Str(kind) == "item_inspect")
                    {
                        SendItemDetails(player, obj);
                        continue;
                    }
                    if (Str(kind) != "map_view" || !mapEnabled || mapUnsupported) continue;
                    string mode = Str(obj["mode"]);
                    if (mode != "overview" && mode != "follow" && mode != "manual") continue;
                    int seq = Int(obj["seq"]);
                    if (seq <= viewSequence || seq > 1000000000) continue;
                    viewMode = mode;
                    viewSequence = seq;
                    viewX = Math.Max(0, Math.Min(20000, Int(obj["centerX"])));
                    viewY = Math.Max(0, Math.Min(20000, Int(obj["centerY"])));
                    viewStep = Math.Max(1, Math.Min(128, Int(obj["step"])));
                    viewActive = !obj.ContainsKey("active") || Bool(obj["active"]);
                    binaryPatches = obj.TryGetValue("binaryPatches", out object binary) && Bool(binary);
                    mapJob = null;
                    mapFrame = null;
                    nextMap = now;
                }
                catch (Exception) { /* malformed or oversized local datagram, ignore */ }
            }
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
            Inventory.Reset(); Equipment.Reset(); Dyes.Reset(); BuffNames.Clear();
        }

        private static void SendPacket(object payload)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(payload));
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
            if (!binaryPatches)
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
                if (mapPixel == null) mapPixel = MakeMapReader(map.GetType());
                if (mapFrame != null && !ReferenceEquals(mapFrame.Map, map)) { mapFrame = null; mapJob = null; }
                int overviewStep = Math.Max((worldWidth + MapWidth - 1) / MapWidth,
                    (worldHeight + MapHeight - 1) / MapHeight);
                int step = viewMode == "overview" ? overviewStep : Math.Min(overviewStep, Math.Max(1, viewStep));
                int spanX = viewMode == "overview" ? worldWidth : Math.Min(worldWidth, MapWidth * step);
                int spanY = viewMode == "overview" ? worldHeight : Math.Min(worldHeight, MapHeight * step);
                int cx = viewMode == "follow" ? px : viewX;
                int cy = viewMode == "follow" ? py : viewY;
                int left = viewMode == "overview" ? 0 : Math.Max(0, Math.Min(worldWidth - spanX, cx - spanX / 2));
                int top = viewMode == "overview" ? 0 : Math.Max(0, Math.Min(worldHeight - spanY, cy - spanY / 2));
                int detailStep = Math.Max(1, Math.Max((spanX + DetailWidth - 1) / DetailWidth,
                    (spanY + DetailHeight - 1) / DetailHeight));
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
                    var frame = new MapFrame { Map = map, Width = Math.Min(MapWidth, (spanX + step - 1) / step),
                        Height = Math.Min(MapHeight, (spanY + step - 1) / step),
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
            Program.Log("Map snapshot failed (inventory unaffected): " + ex);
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
                        Program.Log("First explored map sent; preview " + f.Width + "x" + f.Height +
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
            if (main == null || destination == null) return;
            if (mapJob != null)
            {
                long t = profile ? Stopwatch.GetTimestamp() : 0;
                PumpMap(now);
                if (profile) { mapTicks += Stopwatch.GetTimestamp()-t; mapCalls++; }
            }
            if (now < next) return;
            next = now + 250;
            long started = profile ? Stopwatch.GetTimestamp() : 0;
            try
            {
                if (Bool(Static("gameMenu")) || Int(Static("netMode")) != 0) { ResetMapView(); return; }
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
                    {"world",Str(Static("worldName"))}, {"health",Int(Read(player,"statLife"))},
                    {"maxHealth",Int(Read(player,"statLifeMax2"))}, {"mana",Int(Read(player,"statMana"))},
                    {"maxMana",Int(Read(player,"statManaMax2"))}, {"defense",Int(Read(player,"statDefense"))},
                    {"selected",Int(Read(player,"selectedItem"))}, {"dead",Bool(Read(player,"dead"))}, {"buffDetails",buffs}, {"buffs",buffs.Select(buff => buff.name).ToArray()}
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
                    Inventory.Write(payload, "inventory", Read(player,"inventory") as Array, animations, full);
                    Equipment.Write(payload, "equipment", Read(player,"armor") as Array, animations, full);
                    Dyes.Write(payload, "dyes", Read(player,"dye") as Array, animations, full);
                    if (full) nextFullItems = now + 3000;
                }
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(payload));
                if (bytes.Length <= 60000)
                {
                    if (socket == null) socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                    socket.SendTo(bytes, destination);
                    if (!first) { first = true; Program.Log("First state packet sent"); }
                    ReadPanelRequests(player, now);
                    TrySendMap(tileX, tileY, now);
                }
            }
            catch (Exception ex)
            {
                Program.Log("Snapshot failed: " + ex);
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
                        Program.Log(string.Format("Profile: state {0:F3} ms/call ({1}), map {2:F3} ms/update ({3}); total work {4:F1} ms",
                            stateTicks*ms/Math.Max(1,stateCalls), stateCalls, mapTicks*ms/Math.Max(1,mapCalls), mapCalls, (stateTicks+mapTicks)*ms));
                        Program.Log(string.Format("Profile: map patches sampled {0}, reused {1}",sampledPatches,reusedPatches));
                        nextProfile = now+15000; stateTicks=mapTicks=stateCalls=mapCalls=sampledPatches=reusedPatches=0;
                    }
                }
            }
        }
    }
}
