using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace TerrariaDSVanilla
{
    // Pictures, the interface font and the scenery for a panel that has no access to the game's
    // files. Everything comes from what the running game has loaded; nothing is stored or shipped.
    public static partial class Telemetry
    {
        // Picture groups a panel may ask for, with the TextureAssets array each one comes from.
        private static readonly Dictionary<string, string> IconGroups = new Dictionary<string, string> {
            { "item", "Item" }, { "buff", "Buff" }, { "town", "NpcHead" }, { "boss", "NpcHeadBoss" }, { "npc", "Npc" },
            { "emote", "Extra" }, { "bg", "Background" }, { "under", "Underworld" }, { "info", "InfoIcon" }, { "ui", "" } };
        // The page refers to these by position.
        private static readonly string[] UiIcons = { "SpawnPoint", "SpawnBed", "MapDeath", "Heart", "Heart2", "Mana",
            "InventoryBack", "InventoryBack2", "InventoryBack3", "InventoryBack5", "InventoryBack6", "InventoryBack7",
            "InventoryBack8", "InventoryBack10", "InventoryBack12", "InventoryBack14", "Trash" };
        private const int EmoteSheet = 48, MaxPicture = 1024 * 1024, EmptyBubble = 1000;
        private static readonly HashSet<string> failedGroups = new HashSet<string>();
        private static readonly Dictionary<string, MethodInfo> loaders = new Dictionary<string, MethodInfo>();
        private static MethodInfo getPixels;
        private static uint[] emotePixels;

        private static void SendIcon(KeyValuePair<string, int> wanted)
        {
            string group = wanted.Key;
            int id = wanted.Value;
            if (failedGroups.Contains(group)) return;
            try
            {
                var textures = main.Assembly.GetType("Terraria.GameContent.TextureAssets");
                object asset;
                if (group == "ui")
                {
                    if (id < 0 || id >= UiIcons.Length) return;
                    asset = Read(textures, null, UiIcons[id]);
                }
                else
                {
                    var assets = Read(textures, null, IconGroups[group]) as Array ?? throw new MissingMemberException("TextureAssets." + IconGroups[group]);
                    int index = group == "emote" ? EmoteSheet : id;
                    if (id < 0 || index >= assets.Length) return;
                    // These are loaded when first drawn, through the game's own loaders.
                    if (group == "item") LoadThrough("LoadItem", id);
                    else if (group == "npc") LoadThrough("LoadNPC", id);
                    else if (group == "bg") LoadThrough("LoadBackground", id);
                    asset = assets.GetValue(index);
                }
                var texture = asset != null && Bool(Read(asset, "IsLoaded")) ? Read(asset, "Value") : null;
                if (texture == null) return;
                int width = Int(Read(texture, "Width")), height = Int(Read(texture, "Height"));
                if (width <= 0 || height <= 0 || width * height > 4 * MaxPicture) return;
                uint[] pixels = group == "emote" && emotePixels != null ? emotePixels : Pixels(texture, width, height);
                int left = 0, top = 0, w = width, h = height, step = 1;
                if (group == "item") h = Math.Max(1, height / AnimationFrames(Static("itemAnimations") as Array, id));
                else if (group == "npc")
                {
                    var frames = Static("npcFrameCount") as int[];
                    if (frames != null && id < frames.Length && frames[id] > 0) h = Math.Max(1, height / frames[id]);
                }
                else if (group == "emote")
                {
                    emotePixels = pixels;
                    if (emoteSheetRows <= 0) return;
                    // Eight columns: each emote has two frames, four emotes to a row under the empty bubbles.
                    w = width / 8; h = height / emoteSheetRows;
                    left = (id == EmptyBubble ? 1 : id % 4 * 2) * w; top = id == EmptyBubble ? 0 : (id / 4 + 1) * h;
                    if (top + h > height) return;
                }
                // Backgrounds are drawn at twice their real resolution.
                else if (group == "bg" && width > 64 || group == "under") step = 2;
                if (w * h > 2 * MaxPicture) return;
                // Packing takes longer than reading, so it happens beside the game.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        string png = Convert.ToBase64String(Png(pixels, width, left, top, w, h, step));
                        if (png.Length < 1000 * 1000) SendPacket(new { version = 1, kind = "icon", group, id, png });
                    }
                    catch (Exception ex) { log("Picture " + group + " " + id + " not packed: " + ex.Message); }
                });
            }
            catch (Exception ex)
            {
                if (ex is MissingMemberException) failedGroups.Add(group);
                log("Picture " + group + " " + id + " failed: " + (ex.InnerException ?? ex).Message);
            }
        }

        private static void LoadThrough(string name, int id)
        {
            if (!loaders.TryGetValue(name, out var loader))
                loaders[name] = loader = main.GetMethod(name, Flags, null, new[] { typeof(int) }, null) ?? throw new MissingMemberException("Main." + name);
            loader.Invoke(loader.IsStatic ? null : Static("instance"), new object[] { id });
        }

        private static uint[] Pixels(object texture, int width, int height)
        {
            if (getPixels == null)
            {
                var type = texture.GetType();
                getPixels = type.GetMethods().FirstOrDefault(m => m.Name == "GetData" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                    ?.MakeGenericMethod(typeof(uint)) ?? throw new MissingMemberException("Texture2D.GetData");
            }
            var pixels = new uint[width * height];
            getPixels.Invoke(texture, new object[] { pixels });
            return pixels;
        }

        // The game keeps colours multiplied by their alpha; PNG does not.
        private static byte[] Png(uint[] pixels, int stride, int left, int top, int width, int height, int step)
        {
            int w = Math.Max(1, width / step), h = Math.Max(1, height / step);
            var raw = new byte[h * (1 + w * 4)];
            int o = 0;
            for (int y = 0; y < h; y++)
            {
                o++;
                int from = (top + y * step) * stride + left;
                for (int x = 0; x < w; x++, from += step)
                {
                    uint p = pixels[from], a = p >> 24;
                    raw[o++] = Straight(p & 255, a); raw[o++] = Straight(p >> 8 & 255, a);
                    raw[o++] = Straight(p >> 16 & 255, a); raw[o++] = (byte)a;
                }
            }
            uint low = 1, high = 0;
            foreach (byte b in raw) { low = (low + b) % 65521; high = (high + low) % 65521; }
            using (var body = new MemoryStream())
            {
                body.WriteByte(0x78); body.WriteByte(0x9c);
                using (var deflate = new DeflateStream(body, CompressionMode.Compress, true)) deflate.Write(raw, 0, raw.Length);
                WriteBig(body, high << 16 | low);
                using (var png = new MemoryStream())
                {
                    png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
                    using (var head = new MemoryStream())
                    {
                        WriteBig(head, (uint)w); WriteBig(head, (uint)h);
                        head.Write(new byte[] { 8, 6, 0, 0, 0 }, 0, 5);
                        WriteChunk(png, "IHDR", head.ToArray());
                    }
                    WriteChunk(png, "IDAT", body.ToArray());
                    WriteChunk(png, "IEND", new byte[0]);
                    return png.ToArray();
                }
            }
        }

        private static byte Straight(uint value, uint alpha) =>
            alpha == 0 ? (byte)0 : alpha == 255 ? (byte)value : (byte)Math.Min(255, (value * 255 + alpha / 2) / alpha);

        private static void WriteBig(Stream stream, uint value)
        {
            for (int shift = 24; shift >= 0; shift -= 8) stream.WriteByte((byte)(value >> shift));
        }

        private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
        {
            uint c = (uint)n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ c >> 1 : c >> 1;
            return c;
        }).ToArray();

        private static void WriteChunk(Stream stream, string name, byte[] data)
        {
            WriteBig(stream, (uint)data.Length);
            var all = System.Text.Encoding.ASCII.GetBytes(name).Concat(data).ToArray();
            uint crc = 0xffffffff;
            foreach (byte b in all) crc = CrcTable[(crc ^ b) & 255] ^ crc >> 8;
            stream.Write(all, 0, all.Length);
            WriteBig(stream, ~crc);
        }

        // The interface font: for each character its shape as coverage per pixel, where it sits on
        // the line and how far it advances. The page turns the shapes into a font of its own.
        private static void SendFont()
        {
            if (failedGroups.Contains("font")) return;
            try
            {
                var asset = Read(main.Assembly.GetType("Terraria.GameContent.FontAssets"), null, "MouseText");
                var font = asset != null && Bool(Read(asset, "IsLoaded")) ? Read(asset, "Value") : null;
                if (font == null) return;
                var characters = Read(font, "_spriteCharacters") as IDictionary ?? throw new MissingMemberException("DynamicSpriteFont._spriteCharacters");
                var pages = new Dictionary<object, KeyValuePair<int, uint[]>>();
                var glyphs = new List<object>();
                foreach (DictionaryEntry entry in characters)
                {
                    int code = Convert.ToInt32((char)entry.Key);
                    // Latin with its accents, Cyrillic and common punctuation.
                    if (code < 32 || code > 0x17f && (code < 0x400 || code > 0x45f) && (code < 0x2010 || code > 0x203a) &&
                        code != 0x20ac && code != 0x2122) continue;
                    var texture = Read(entry.Value, "Texture");
                    var glyph = Read(entry.Value, "Glyph");
                    var padding = Read(entry.Value, "Padding");
                    var kerning = Read(entry.Value, "Kerning");
                    if (!pages.TryGetValue(texture, out var page))
                        pages[texture] = page = new KeyValuePair<int, uint[]>(Int(Read(texture, "Width")), Rendered(texture));
                    int x = Int(Read(glyph, "X")), y = Int(Read(glyph, "Y")), w = Int(Read(glyph, "Width")), h = Int(Read(glyph, "Height"));
                    var alpha = new byte[w * h];
                    for (int i = 0; i < alpha.Length; i++) alpha[i] = (byte)(page.Value[(y + i / w) * page.Key + x + i % w] >> 24);
                    glyphs.Add(new object[] { code, w, h, Int(Read(padding, "X")), Int(Read(padding, "Y")),
                        Convert.ToSingle(Read(kerning, "X")), Convert.ToSingle(Read(kerning, "Y")), Convert.ToSingle(Read(kerning, "Z")),
                        Convert.ToBase64String(alpha) });
                }
                SendPacket(new { version = 1, kind = "font", line = Int(Read(font, "LineSpacing")), spacing = Convert.ToSingle(Read(font, "CharacterSpacing")), glyphs });
            }
            catch (Exception ex)
            {
                failedGroups.Add("font");
                log("Font not available: " + (ex.InnerException ?? ex).Message);
            }
        }

        // Font pages are stored compressed, which cannot be read back everywhere. Drawing the page
        // once to an ordinary surface gives plain pixels on every renderer.
        private static uint[] Rendered(object texture)
        {
            int width = Int(Read(texture, "Width")), height = Int(Read(texture, "Height"));
            var device = Read(texture, "GraphicsDevice");
            var graphics = texture.GetType().Assembly;
            Type Find(string name) => graphics.GetType("Microsoft.Xna.Framework.Graphics." + name) ?? device.GetType().Assembly.GetType("Microsoft.Xna.Framework.Graphics." + name)
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Microsoft.Xna.Framework.Graphics." + name)).FirstOrDefault(t => t != null)
                ?? throw new MissingMemberException(name);
            Type targetType = Find("RenderTarget2D"), batchType = Find("SpriteBatch"), sortType = Find("SpriteSortMode"), blendType = Find("BlendState");
            var draw = batchType.GetMethods().First(m => m.Name == "Draw" && m.GetParameters().Length == 3 && m.GetParameters()[1].ParameterType.Name == "Vector2");
            var colorType = draw.GetParameters()[2].ParameterType;
            var getTargets = device.GetType().GetMethod("GetRenderTargets", Type.EmptyTypes);
            var setTargets = device.GetType().GetMethods().First(m => m.Name == "SetRenderTargets");
            var setTarget = device.GetType().GetMethod("SetRenderTarget", new[] { targetType });
            var before = getTargets.Invoke(device, null) as Array;
            using (var target = (IDisposable)Activator.CreateInstance(targetType, device, width, height))
            using (var batch = (IDisposable)Activator.CreateInstance(batchType, device))
            {
                try
                {
                    setTarget.Invoke(device, new object[] { target });
                    batchType.GetMethod("Begin", new[] { sortType, blendType }).Invoke(batch, new[] { Enum.Parse(sortType, "Deferred"), Read(blendType, null, "Opaque") });
                    draw.Invoke(batch, new[] { texture, Activator.CreateInstance(draw.GetParameters()[1].ParameterType), Read(colorType, null, "White") });
                    batchType.GetMethod("End", Type.EmptyTypes).Invoke(batch, null);
                }
                finally
                {
                    if (before != null && before.Length > 0) setTargets.Invoke(device, new object[] { before });
                    else setTarget.Invoke(device, new object[] { null });
                }
                return Pixels(target, width, height);
            }
        }

        // The backgrounds the game is drawing where the player stands, far to near, from the tables
        // its own background code uses.
        private static bool sceneryFailed;

        private static IEnumerable<int> Ids(object table) =>
            (table as int[] ?? (table is int one ? new[] { one } : new int[0])).Where(id => id >= 0);

        private static int[] Layers(object player, bool underworld, bool deep)
        {
            if (sceneryFailed) return new int[0];
            try
            {
                if (underworld) return Ids(Static("underworldBG")).Take(5).Reverse().ToArray();
                if (deep)
                {
                    var cave = Static("_drawBackground_backTexture") as int[];
                    int slot = Bool(Read(player, "ZoneRockLayerHeight")) ? 3 : 1;
                    return cave != null && cave.Length > slot && cave[slot] > 0 ? new[] { cave[slot] } : new int[0];
                }
                if (Bool(Read(player, "ZoneSkyHeight"))) return new int[0];
                int style = Int(Static("bgStyle"));
                IEnumerable<int> far = new int[0], near;
                switch (style)
                {
                    case 0: case 10: case 11: case 12:
                        string region = (style == 0 ? 1 : style - 8).ToString();
                        far = Ids(Static("treeMntBGSet" + region)); near = Ids(Static("treeBGSet" + region)); break;
                    case 1: far = new[] { 23, 22 }; near = Ids(Static("corruptBG")); break;
                    case 3: near = Ids(Static("jungleBG")); break;
                    case 4: near = Ids(Static("oceanBG")); break;
                    case 6: near = Ids(Static("hallowBG")); break;
                    case 7: far = Ids(Static("snowMntBG")); near = Ids(Static("snowBG")); break;
                    case 8: far = new[] { 24, 42 }; near = Ids(Static("crimsonBG")); break;
                    case 9: far = new[] { 246, 247 }; near = Ids(Static("mushroomBG")); break;
                    case 2: case 5: case 13: case 14:
                        far = new[] { 24, 25 };
                        near = Ids(Read(Read(Static("desertBackgroundSet"), style == 2 ? "Pure" : style == 5 ? "Corrupt" : style == 13 ? "Hallow" : "Crimson"), "Backgrounds")); break;
                    default: near = new int[0]; break;
                }
                return far.Concat(near).Distinct().Take(6).ToArray();
            }
            catch (Exception ex)
            {
                sceneryFailed = true;
                log("Scenery unavailable: " + (ex.InnerException ?? ex).Message);
                return new int[0];
            }
        }
    }
}
