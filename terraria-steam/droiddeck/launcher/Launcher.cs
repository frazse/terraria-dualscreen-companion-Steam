using System;
using System.IO;
using System.Reflection;

namespace TerrariaDSDroidDeck
{
    // DroidDeck starts this program in place of Terraria.exe. It runs the game through the same
    // patch-free launcher as the Mac bridge; the bridge finds DroidDeck's link in the environment.
    internal static class Launcher
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // Carried inside this file, so the game's own copy of the library is never shadowed.
            AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
            {
                var name = new AssemblyName(request.Name);
                if (name.Name != "Newtonsoft.Json" || name.Version == null || name.Version.Major != 13) return null;
                using (var resource = typeof(Launcher).Assembly.GetManifestResourceStream("Newtonsoft.Json.dll"))
                using (var copy = new MemoryStream())
                {
                    resource.CopyTo(copy);
                    return Assembly.Load(copy.ToArray());
                }
            };
            StartLog();
            return TerrariaDSMac.Program.Main(args);
        }

        // One small log per launch in the prefix's temporary folder.
        private static void StartLog()
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TERRARIADS_MAC_LOG"))) return;
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "terrariads.log");
                File.WriteAllText(path, "");
                Environment.SetEnvironmentVariable("TERRARIADS_MAC_LOG", path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }
}
