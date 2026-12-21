using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        private static bool first;

        internal static bool Configure()
        {
            token = Environment.GetEnvironmentVariable("TERRARIADS_TOKEN");
            int port;
            if (string.IsNullOrEmpty(token) || token.Length < 16 || token.Length > 128 ||
                !int.TryParse(Environment.GetEnvironmentVariable("TERRARIADS_PORT"), out port) ||
                port < 1024 || port > 65535) return false;
            destination = new IPEndPoint(IPAddress.Loopback, port);
            return true;
        }

        internal static void Bind(Assembly game, Type type)
        {
            main = type;
            lang = game.GetType("Terraria.Lang");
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

        public static void AfterUpdate()
        {
            long now = Clock.ElapsedMilliseconds;
            if (main == null || destination == null || now < next) return;
            next = now + 250;
            try
            {
                if (Bool(Static("gameMenu")) || Int(Static("netMode")) != 0) return;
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
