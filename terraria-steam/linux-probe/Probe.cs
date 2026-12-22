using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace TerrariaDSLinux
{
    public static class Probe
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance;
        private static Type main;
        private static int destinationPort;
        private static string token;
        private static bool initialized, firstPacket, failed;

        [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
        private static extern int terrariads_send(byte[] packet, int length, int port);

        private static object Read(Type type, object target, string name)
        {
            var field = type.GetField(name, Flags);
            return field != null ? field.GetValue(target) : type.GetProperty(name, Flags)?.GetValue(target, null);
        }

        private static object Read(object target, string name) => Read(target.GetType(), target, name);

        public static void Tick()
        {
            if (failed) return;
            try { Sample(); }
            catch (Exception ex)
            {
                failed = true;
                Log("Probe disabled: " + ex);
            }
        }

        private static void Log(string message)
        {
            var path = Environment.GetEnvironmentVariable("TERRARIADS_LINUX_LOG");
            if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, message + Environment.NewLine);
        }

        private static void Sample()
        {
            if (!initialized)
            {
                initialized = true;
                string session = Environment.GetEnvironmentVariable("TERRARIADS_TOKEN");
                if (!Guid.TryParseExact(session, "D", out _) ||
                    !int.TryParse(Environment.GetEnvironmentVariable("TERRARIADS_PORT"), out int port) ||
                    port < 1024 || port > 65535) return;
                main = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(assembly => assembly.GetType("Terraria.Main"))
                    .FirstOrDefault(type => type != null);
                if (main == null) return;
                token = session;
                destinationPort = port;
            }

            if (destinationPort == 0 || Convert.ToBoolean(Read(main, null, "gameMenu")) ||
                Convert.ToInt32(Read(main, null, "netMode")) != 0) return;
            var player = Read(main, null, "LocalPlayer");
            if (player == null || !Convert.ToBoolean(Read(player, "active"))) return;
            var center = Read(player, "Center");
            if (center == null) return;
            int x = (int)(Convert.ToSingle(Read(center, "X")) / 16);
            int y = (int)(Convert.ToSingle(Read(center, "Y")) / 16);
            var packet = string.Format(CultureInfo.InvariantCulture,
                "{{\"version\":1,\"kind\":\"state\",\"token\":\"{0}\",\"player\":\"Linux probe\",\"world\":\"Position telemetry\"," +
                "\"tileX\":{1},\"tileY\":{2},\"health\":{3},\"maxHealth\":{4},\"mana\":{5},\"maxMana\":{6},\"defense\":{7}}}",
                token, x, y, Convert.ToInt32(Read(player, "statLife")), Convert.ToInt32(Read(player, "statLifeMax2")),
                Convert.ToInt32(Read(player, "statMana")), Convert.ToInt32(Read(player, "statManaMax2")),
                Convert.ToInt32(Read(player, "statDefense")));
            byte[] data = Encoding.UTF8.GetBytes(packet);
            if (terrariads_send(data, data.Length, destinationPort) != data.Length) return;
            if (!firstPacket)
            {
                firstPacket = true;
                Log("First Linux position packet sent");
            }
        }
    }
}
