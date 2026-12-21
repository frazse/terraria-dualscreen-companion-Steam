using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;

namespace TerrariaDualScreenSteam;

public sealed class CompanionSystem : ModSystem
{
    private Socket? socket;
    private IPEndPoint? destination;
    private string token = "";
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long nextState, nextMap, retry;
    private const int MapWidth = 96, MapHeight = 80, Step = 2;

    public override void Load()
    {
        token = Environment.GetEnvironmentVariable("TERRARIADS_TOKEN") ?? "";
        if (Main.dedServ || token.Length < 16 || token.Length > 128 ||
            !int.TryParse(Environment.GetEnvironmentVariable("TERRARIADS_PORT"), out int port) ||
            port < 1024 || port > 65535)
            return;
        destination = new IPEndPoint(IPAddress.Loopback, port);
        Mod.Logger.Info("TerrariaDS telemetry enabled (single-player only)");
    }

    private void Close()
    {
        socket?.Dispose();
        socket = null;
    }

    public override void Unload()
    {
        Close();
        destination = null;
    }

    private void Send(object payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > 60000) return;
        socket ??= new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            Blocking = false
        };
        socket.SendTo(bytes, destination!);
    }

    private static object Slot(Item item, int index) => new
    {
        slot = index,
        name = item.IsAir ? "" : item.Name,
        type = item.IsAir ? 0 : item.type,
        stack = item.IsAir ? 0 : item.stack,
        rare = item.rare,
        favorite = item.favorited
    };

    public override void PostUpdateEverything()
    {
        if (destination == null || Main.gameMenu || Main.netMode != NetmodeID.SinglePlayer)
            return;
        Player p = Main.LocalPlayer;
        if (!p.active) return;

        long now = clock.ElapsedMilliseconds;
        if (now < retry || now < nextState) return;
        nextState = now + 250;
        try
        {
            Send(new
            {
                version = 1, kind = "state", token,
                player = p.name, world = Main.worldName,
                health = p.statLife, maxHealth = p.statLifeMax2,
                mana = p.statMana, maxMana = p.statManaMax2,
                defense = (int)p.statDefense, selected = p.selectedItem,
                dead = p.dead,
                inventory = p.inventory.Select(Slot).ToArray(),
                equipment = p.armor.Select(Slot).ToArray(),
                buffs = p.buffType.Where(x => x > 0).Select(x => Lang.GetBuffName(x)).ToArray()
            });
            if (now >= nextMap)
            {
                nextMap = now + 1000;
                SendMap(p);
            }
        }
        catch (SocketException)
        {
            Close();
            retry = now + 2000;
        }
        catch (Exception e)
        {
            Mod.Logger.Warn("TerrariaDS snapshot failed; retrying in 10 seconds: " + e.Message);
            Close();
            retry = now + 10000;
        }
    }

    // Only the player's explored map is read, never the unexplored world tile array.
    private void SendMap(Player p)
    {
        if (Main.Map == null) return;
        int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
        int left = px - MapWidth / 2 * Step, top = py - MapHeight / 2 * Step;
        byte[] pixels = new byte[MapWidth * MapHeight * 3];
        for (int y = 0; y < MapHeight; y++)
        for (int x = 0; x < MapWidth; x++)
        {
            int wx = left + x * Step, wy = top + y * Step;
            if (wx < 0 || wy < 0 || wx >= Main.maxTilesX || wy >= Main.maxTilesY) continue;
            MapTile tile = Main.Map[wx, wy];
            if (tile.Light == 0) continue;
            var color = MapHelper.GetMapTileXnaColor(ref tile);
            int i = (y * MapWidth + x) * 3;
            pixels[i] = color.R;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.B;
        }
        Send(new { version = 1, kind = "map", token, width = MapWidth, height = MapHeight,
            pixels = Convert.ToBase64String(pixels), x = MapWidth / 2, y = MapHeight / 2 });
    }
}
