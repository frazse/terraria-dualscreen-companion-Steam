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
        private static readonly Dictionary<Tuple<Type, string>, MemberInfo> Members =
            new Dictionary<Tuple<Type, string>, MemberInfo>();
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
        private const int MapWidth = 120, MapHeight = 100;
        private sealed class MapJob
        {
            public object Map;
            public int Width, Height, Step, Left, Top, PlayerX, PlayerY, WorldWidth, WorldHeight, Sequence, Index;
            public string Mode;
            public byte[] Pixels;
            public long Started;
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
            mapEnabled = Environment.GetEnvironmentVariable("TERRARIADS_MAP") != "0";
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
            var key = Tuple.Create(type, name);
            MemberInfo member;
            lock (Members)
            {
                if (!Members.TryGetValue(key, out member))
                {
                    member = (MemberInfo)type.GetField(name, Flags) ?? type.GetProperty(name, Flags);
                    Members[key] = member;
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
        private static object[] Slots(object value)
        {
            var items = value as Array;
            if (items == null) return new object[0];
            var result = new object[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                var item = items.GetValue(i);
                int type = Int(Read(item, "type")), stack = Int(Read(item, "stack"));
                result[i] = new { slot = i, type, stack, name = type > 0 && stack > 0 ? Str(Read(item, "Name")) : "",
                    rare = Int(Read(item, "rare")), favorite = Bool(Read(item, "favorited")) };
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
            return 0;
        }

        // A request changes only the companion's map viewport, never the game or its camera.
        private static void ReadMapRequests(long now)
        {
            if (socket == null) return;
            var buffer = new byte[1024];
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
                        !obj.ContainsKey("kind") || Str(obj["kind"]) != "map_view" ||
                        !obj.ContainsKey("version") || Int(obj["version"]) != 1) continue;
                    string mode = Str(obj["mode"]);
                    if (mode != "overview" && mode != "follow" && mode != "manual") continue;
                    int seq = Int(obj["seq"]);
                    if (seq <= viewSequence || seq > 1000000000) continue;
                    viewMode = mode;
                    viewSequence = seq;
                    viewX = Math.Max(0, Math.Min(20000, Int(obj["centerX"])));
                    viewY = Math.Max(0, Math.Min(20000, Int(obj["centerY"])));
                    viewStep = Math.Max(1, Math.Min(128, Int(obj["step"])));
                    mapJob = null;
                    nextMap = now;
                }
                catch (Exception) { /* malformed or oversized local datagram, ignore */ }
            }
        }

        private static void ResetMapView()
        {
            mapJob = null;
            nextMap = 0;
            viewMode = "overview";
            viewSequence = 0;
            viewStep = 2;
        }

        private static void TrySendMap(object player, long now)
        {
            if (!mapEnabled || mapUnsupported) return;
            try
            {
                ReadMapRequests(now);
                if (mapJob != null || now < nextMap) return;
                var map = Static("Map");
                if (map == null) return;
                int worldWidth = Int(Static("maxTilesX")), worldHeight = Int(Static("maxTilesY"));
                if (worldWidth <= 0 || worldHeight <= 0) return;
                var center = Read(player, "Center");
                if (center == null) throw new MissingMemberException("Player.Center");
                int px = (int)(Convert.ToSingle(Read(center, "X")) / 16f);
                int py = (int)(Convert.ToSingle(Read(center, "Y")) / 16f);
                if (mapPixel == null) mapPixel = MakeMapReader(map.GetType());
                int overviewStep = Math.Max((worldWidth + MapWidth - 1) / MapWidth,
                    (worldHeight + MapHeight - 1) / MapHeight);
                int step = viewMode == "overview" ? overviewStep : Math.Min(overviewStep, Math.Max(1, viewStep));
                int width = Math.Min(MapWidth, (worldWidth + step - 1) / step);
                int height = Math.Min(MapHeight, (worldHeight + step - 1) / step);
                int cx = viewMode == "follow" ? px : viewX;
                int cy = viewMode == "follow" ? py : viewY;
                int left = viewMode == "overview" ? 0 : Math.Max(0, Math.Min(worldWidth - width * step, cx - width * step / 2));
                int top = viewMode == "overview" ? 0 : Math.Max(0, Math.Min(worldHeight - height * step, cy - height * step / 2));
                mapJob = new MapJob { Map = map, Width = width, Height = height, Step = step, Left = left,
                    Top = top, PlayerX = px, PlayerY = py, WorldWidth = worldWidth, WorldHeight = worldHeight,
                    Sequence = viewSequence, Mode = viewMode, Pixels = new byte[width * height * 3], Started = now };
            }
            catch (Exception ex) { MapFailure(ex, now); }
        }

        private static void MapFailure(Exception ex, long now)
        {
            Program.Log("Map snapshot failed (inventory unaffected): " + ex);
            mapJob = null;
            nextMap = now + 10000;
            if (ex is MissingMethodException || ex is MissingMemberException) mapUnsupported = true;
        }

        private static int Sample(MapJob job, int x, int y)
        {
            if (x < 0 || y < 0 || x >= job.WorldWidth || y >= job.WorldHeight) return 0;
            return mapPixel(job.Map, x, y);
        }

        // Divide the scan over game updates, targeting ~1.5 ms of sampling per update.
        private static void PumpMap(long now)
        {
            var job = mapJob;
            if (job == null) return;
            try
            {
                if (Bool(Static("gameMenu")) || Int(Static("netMode")) != 0 ||
                    !ReferenceEquals(job.Map, Static("Map"))) { ResetMapView(); return; }
                long start = Stopwatch.GetTimestamp();
                long budget = Math.Max(1, Stopwatch.Frequency * 15 / 10000);
                int end = Math.Min(job.Width * job.Height, job.Index + 512);
                while (job.Index < end)
                {
                    int ix = job.Index % job.Width, iy = job.Index / job.Width;
                    int x = job.Left + ix * job.Step, y = job.Top + iy * job.Step;
                    int wx = Math.Min(job.WorldWidth - 1, x + job.Step / 2);
                    int wy = Math.Min(job.WorldHeight - 1, y + job.Step / 2);
                    int rgb = Sample(job, wx, wy);
                    // Coarse world overview: try four extra locations if the center is dark.
                    // This is a sampled overview, not an exact full-resolution image.
                    if (rgb == 0 && job.Step >= 16)
                    {
                        int q = job.Step / 4;
                        rgb = Sample(job, wx-q, wy-q);
                        if (rgb == 0) rgb = Sample(job, wx+q, wy-q);
                        if (rgb == 0) rgb = Sample(job, wx-q, wy+q);
                        if (rgb == 0) rgb = Sample(job, wx+q, wy+q);
                    }
                    int offset = job.Index * 3;
                    job.Pixels[offset] = (byte)(rgb >> 16);
                    job.Pixels[offset + 1] = (byte)(rgb >> 8);
                    job.Pixels[offset + 2] = (byte)rgb;
                    job.Index++;
                    if (job.Index % 16 == 0 && Stopwatch.GetTimestamp() - start >= budget) break;
                }
                if (job.Index < job.Width * job.Height) return;
                var payload = new { version = 1, kind = "map", token, width = job.Width, height = job.Height,
                    pixels = Convert.ToBase64String(job.Pixels),
                    x = (job.PlayerX - job.Left) / (double)job.Step,
                    y = (job.PlayerY - job.Top) / (double)job.Step,
                    originX = job.Left, originY = job.Top, step = job.Step,
                    worldWidth = job.WorldWidth, worldHeight = job.WorldHeight,
                    playerX = job.PlayerX, playerY = job.PlayerY, seq = job.Sequence, mode = job.Mode };
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(payload));
                if (bytes.Length <= 60000 && socket != null)
                {
                    socket.SendTo(bytes, destination);
                    if (!firstMap)
                    {
                        firstMap = true;
                        Program.Log("First explored map sent; " + job.Width + "x" + job.Height +
                            ", step " + job.Step + ", mode " + job.Mode + ", scanned over " + (now-job.Started) + " ms");
                    }
                }
                mapJob = null;
                nextMap = now + 1000;
            }
            catch (Exception ex) { MapFailure(ex, now); }
        }

        public static void AfterUpdate()
        {
            long now = Clock.ElapsedMilliseconds;
            if (main == null || destination == null) return;
            if (mapJob != null) PumpMap(now);
            if (now < next) return;
            next = now + 250;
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
                var buffs = (Read(player, "buffType") as int[] ?? new int[0]).Where(x => x > 0)
                    .Select(x => buffName == null ? "Buff " + x : Str(buffName.Invoke(null, new object[] { x }))).ToArray();
                var payload = new {
                    version = 1, kind = "state", token, player = Str(Read(player, "name")), world = Str(Static("worldName")),
                    health = Int(Read(player, "statLife")), maxHealth = Int(Read(player, "statLifeMax2")),
                    mana = Int(Read(player, "statMana")), maxMana = Int(Read(player, "statManaMax2")),
                    defense = Int(Read(player, "statDefense")), selected = Int(Read(player, "selectedItem")),
                    dead = Bool(Read(player, "dead")), inventory = Slots(Read(player, "inventory")),
                    equipment = Slots(Read(player, "armor")), buffs
                };
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(payload));
                if (bytes.Length <= 60000)
                {
                    if (socket == null) socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                    socket.SendTo(bytes, destination);
                    if (!first) { first = true; Program.Log("First state packet sent; inventory slots: " + payload.inventory.Length); }
                    TrySendMap(player, now);
                }
            }
            catch (Exception ex)
            {
                Program.Log("Snapshot failed: " + ex);
                next = now + 10000;
            }
        }
    }
}
