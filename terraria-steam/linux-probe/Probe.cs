using System;
using System.IO;
using System.Linq;
using System.Reflection;
using TerrariaDSVanilla;

namespace TerrariaDSLinux
{
    public static class Probe
    {
        private static bool initialized, enabled;

        private static void Log(string message)
        {
            var path = Environment.GetEnvironmentVariable("TERRARIADS_LINUX_LOG");
            if (string.IsNullOrEmpty(path)) return;
            try { File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static void Tick()
        {
            if (!initialized)
            {
                initialized = true;
                try
                {
                    if (!Telemetry.Configure()) return;
                    string path = Path.Combine(Path.GetDirectoryName(typeof(Probe).Assembly.Location), "Newtonsoft.Json.dll");
                    Assembly.LoadFrom(path);
                    var main = AppDomain.CurrentDomain.GetAssemblies()
                        .Select(assembly => assembly.GetType("Terraria.Main"))
                        .FirstOrDefault(type => type != null);
                    if (main == null) return;
                    Telemetry.Bind(main.Assembly, main, Log);
                    enabled = true;
                    Log("Shared Terraria telemetry initialized");
                }
                catch (Exception ex) { Log("Linux telemetry disabled: " + ex); }
            }
            if (enabled) Telemetry.AfterUpdate();
        }
    }
}
