using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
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
                    Telemetry.Bind(game, main, Log);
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

}
