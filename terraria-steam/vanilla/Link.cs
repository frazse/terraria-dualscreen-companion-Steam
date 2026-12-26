using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace TerrariaDSVanilla
{
    // The DroidDeck transport: one TCP connection, one JSON message per line, instead of UDP
    // datagrams. The connection exists only while the panel's page is open, so it also decides
    // when anything is read from the game and when the game's own HUD is hidden.
    public static partial class Telemetry
    {
        private sealed class Connection
        {
            public readonly ConcurrentQueue<string> Incoming = new ConcurrentQueue<string>();
            public readonly BlockingCollection<byte[]> Outgoing = new BlockingCollection<byte[]>();
            public volatile bool Alive = true;
            public int QueuedBytes;
        }

        private const int MaxQueuedBytes = 2 * 1024 * 1024, MaxRequestLine = 16 * 1024;
        private static bool linked;
        private static volatile Connection connection;
        private static Connection servedConnection;
        private static readonly Queue<KeyValuePair<string, int>> wantedIcons = new Queue<KeyValuePair<string, int>>();

        // Uses the session DroidDeck gives a game with a companion package turned on.
        private static bool ConfigureLink()
        {
            string secret = Environment.GetEnvironmentVariable("DROIDDECK_COMPANION_TOKEN");
            if (string.IsNullOrEmpty(secret) || secret.IndexOf('\n') >= 0 ||
                !int.TryParse(Environment.GetEnvironmentVariable("DROIDDECK_COMPANION_PORT"), out int port) ||
                port < 1024 || port > 65535) return false;
            linked = true;
            // The secret goes only into the connection's first line, never into messages the page sees.
            token = "";
            // The page has no tabs for the controller to cycle; its button keeps opening the inventory.
            controllerTabs = false;
            new Thread(() => RunLink(port, Encoding.UTF8.GetBytes(secret + "\n")))
                { IsBackground = true, Name = "TerrariaDS link" }.Start();
            return true;
        }

        private static void RunLink(int port, byte[] hello)
        {
            while (true)
            {
                var link = new Connection();
                try
                {
                    using (var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, SendTimeout = 5000 })
                    {
                        client.Connect(IPAddress.Loopback, port);
                        var stream = client.GetStream();
                        stream.Write(hello, 0, hello.Length);
                        new Thread(() => ReadLink(link, stream)) { IsBackground = true, Name = "TerrariaDS requests" }.Start();
                        connection = link;
                        while (link.Alive)
                        {
                            if (!link.Outgoing.TryTake(out byte[] message, 500)) continue;
                            Interlocked.Add(ref link.QueuedBytes, -message.Length);
                            stream.Write(message, 0, message.Length);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException) { }
                catch (Exception ex) when (!(ex is ThreadAbortException)) { log("Panel link: " + ex); }
                link.Alive = false;
                connection = null;
                Thread.Sleep(2000);
            }
        }

        private static void ReadLink(Connection link, Stream stream)
        {
            var buffer = new byte[4096];
            var line = new MemoryStream();
            try
            {
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
                    for (int i = 0; i < count; i++)
                    {
                        if (buffer[i] != '\n')
                        {
                            if (line.Length >= MaxRequestLine) return;
                            line.WriteByte(buffer[i]);
                            continue;
                        }
                        if (link.Incoming.Count < 64) link.Incoming.Enqueue(Encoding.UTF8.GetString(line.ToArray()));
                        line.SetLength(0);
                    }
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException) { }
            finally { link.Alive = false; }
        }

        private static void SendLine(byte[] json)
        {
            var link = connection;
            if (link == null || !link.Alive) return;
            var message = new byte[json.Length + 1];
            Buffer.BlockCopy(json, 0, message, 0, json.Length);
            message[json.Length] = (byte)'\n';
            // A page that stopped reading gets a fresh connection, and with it complete data.
            if (Interlocked.Add(ref link.QueuedBytes, message.Length) > MaxQueuedBytes) { link.Alive = false; return; }
            link.Outgoing.Add(message);
        }

        // Called every frame. False while no page is open: the game then runs as if unmodified.
        private static bool ServeLink(long now)
        {
            var link = connection;
            if (link != null && !link.Alive) link = null;
            if (link != servedConnection)
            {
                servedConnection = link;
                wantedIcons.Clear();
                ResetMapView();
                next = 0;
                if (link == null)
                {
                    hudBase = 0;
                    if (hudApplied > 0) ApplyHud(0);
                    if (pausedByPanel) SetPause(false);
                }
                log(link == null ? "Panel disconnected" : "Panel connected");
            }
            if (link == null) return false;
            panelSeen = now;
            if (wantedIcons.Count > 0) SendIcon(wantedIcons.Dequeue());
            // Answer a touch on the next frame instead of the next state packet.
            if (!link.Incoming.IsEmpty && next - now <= 250) next = now;
            return true;
        }

        private static void ReadLinkRequests(object player, long now)
        {
            var link = servedConnection;
            for (int i = 0; link != null && i < 16 && link.Incoming.TryDequeue(out string line); i++)
            {
                try
                {
                    var request = Decode(line);
                    if (request == null || !request.ContainsKey("version") || Int(request["version"]) != 1 ||
                        !request.TryGetValue("kind", out object kind)) continue;
                    if (Str(kind) == "icons") { WantIcons(request); continue; }
                    HandleRequest(player, request, Str(kind), now);
                    // Show the result of the touch right away.
                    next = now + 30;
                }
                catch (Exception ex) { log("Request failed: " + (ex.InnerException ?? ex).Message); }
            }
        }

        // In the menus and in multiplayer there is nothing to show, and touches must not wait for the next world.
        private static void SendIdle()
        {
            var link = servedConnection;
            if (link == null) return;
            while (link.Incoming.TryDequeue(out _)) { }
            bool menu = Bool(Static("gameMenu"));
            SendPacket(new { version = 1, kind = "idle", multiplayer = !menu });
        }

        private static void WantIcons(Dictionary<string, object> request)
        {
            foreach (string group in new[] { "item", "buff" })
            {
                if (!request.TryGetValue(group, out object value) || !(value is IEnumerable ids) || value is string) continue;
                foreach (object id in ids)
                {
                    if (wantedIcons.Count >= 400) return;
                    wantedIcons.Enqueue(new KeyValuePair<string, int>(group, Int(id)));
                }
            }
        }

        private static MethodInfo loadItem;
        private static bool iconsFailed;

        // The picture comes from the texture the game has loaded, so the page needs none of its files.
        // Pixels are RGBA with premultiplied alpha, as the game keeps them.
        private static void SendIcon(KeyValuePair<string, int> wanted)
        {
            if (iconsFailed) return;
            int id = wanted.Value;
            try
            {
                bool item = wanted.Key == "item";
                var assets = Read(main.Assembly.GetType("Terraria.GameContent.TextureAssets"), null, item ? "Item" : "Buff") as Array
                    ?? throw new MissingMemberException("TextureAssets");
                if (id <= 0 || id >= assets.Length) return;
                if (item)
                {
                    if (loadItem == null) loadItem = main.GetMethod("LoadItem", Flags, null, new[] { typeof(int) }, null)
                        ?? throw new MissingMemberException("Main.LoadItem");
                    loadItem.Invoke(Static("instance"), new object[] { id });
                }
                var asset = assets.GetValue(id);
                var texture = asset != null && Bool(Read(asset, "IsLoaded")) ? Read(asset, "Value") : null;
                if (texture == null) return;
                int width = Int(Read(texture, "Width")), height = Int(Read(texture, "Height"));
                if (width <= 0 || height <= 0 || width * height > 1024 * 1024) return;
                var pixels = new uint[width * height];
                var getData = Array.Find(texture.GetType().GetMethods(), m => m.Name == "GetData" && m.GetParameters().Length == 1)
                    ?? throw new MissingMemberException("Texture2D.GetData");
                getData.MakeGenericMethod(typeof(uint)).Invoke(texture, new object[] { pixels });
                int frames = item ? AnimationFrames(Static("itemAnimations") as Array, id) : 1;
                int shown = Math.Max(1, height / frames);
                if (width * shown > 128 * 1024) return;
                var bytes = new byte[width * shown * 4];
                Buffer.BlockCopy(pixels, 0, bytes, 0, bytes.Length);
                SendPacket(new { version = 1, kind = "icon", group = wanted.Key, id, width, height = shown,
                    pixels = Convert.ToBase64String(bytes) });
            }
            catch (Exception ex)
            {
                iconsFailed = ex is MissingMemberException;
                log("Icon " + wanted.Key + " " + id + " failed: " + (ex.InnerException ?? ex).Message);
            }
        }
    }
}
