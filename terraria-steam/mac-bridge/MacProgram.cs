using System;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using TerrariaDSVanilla;

namespace TerrariaDSMac
{
    // Runs the game's own entry point and ticks the shared telemetry from Main.OnPreDraw: after Update, before
    // Draw, as the Linux bridge does. No patching, so no Harmony (which the arm64 Mac runtime would need).
    internal static class Program
    {
        private static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly object LogLock = new object();
        private static string logPath;
        private static bool enabled;

        internal static void Log(string value)
        {
            if (logPath == null) return;
            try { lock (LogLock) File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + value + Environment.NewLine); }
            catch { }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            logPath = Environment.GetEnvironmentVariable("TERRARIADS_MAC_LOG");
            if (string.IsNullOrEmpty(logPath)) logPath = null;
            try
            {
                Log("Mac launcher; CLR " + Environment.Version + "; " + IntPtr.Size * 8 + "-bit; base " + Root);
                var game = Assembly.LoadFrom(Path.Combine(Root, "Terraria.exe"));
                if (Telemetry.Configure())
                    new Thread(() => Install(game)) { IsBackground = true, Name = "TerrariaDS setup" }.Start();
                else Log("No companion session; running the game without telemetry.");
                var entry = game.EntryPoint ?? throw new InvalidOperationException("Game entry point missing");
                object result = entry.Invoke(null, entry.GetParameters().Length == 0 ? null : new object[] { args });
                return result is int code ? code : 0;
            }
            catch (Exception ex) { Log("Launcher failed: " + ex); throw; }
        }

        private static void Install(Assembly game)
        {
            Exception last = null;
            for (int i = 0; i < 120; i++)
            {
                Thread.Sleep(500);
                try
                {
                    var main = game.GetType("Terraria.Main", true);
                    if (Telemetry.Read(main, null, "instance") == null) continue;
                    var preDraw = main.GetEvent("OnPreDraw", BindingFlags.Public | BindingFlags.Static)
                        ?? throw new MissingMemberException("Terraria.Main.OnPreDraw");
                    Telemetry.Bind(game, main, Log);
                    enabled = true;
                    // Action<GameTime> that ignores its argument and calls Tick.
                    var handlerType = preDraw.EventHandlerType;
                    var parameter = Expression.Parameter(handlerType.GetMethod("Invoke").GetParameters()[0].ParameterType);
                    var tick = Expression.Call(typeof(Program).GetMethod(nameof(Tick), BindingFlags.NonPublic | BindingFlags.Static));
                    preDraw.AddEventHandler(null, Expression.Lambda(handlerType, tick, parameter).Compile());
                    Log("Telemetry attached to Main.OnPreDraw");
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (i == 0) Log("Waiting for the game: " + ex.Message);
                }
            }
            Log("Could not attach telemetry: " + last);
        }

        private static void Tick()
        {
            if (!enabled) return;
            try { Telemetry.AfterUpdate(); }
            catch (Exception ex) { enabled = false; Log("Telemetry disabled: " + ex); }
        }
    }
}
