"""Reads pictures and the interface font from an installed Terraria, for previewing the page. Nothing is written to disk.

Needs libarchive: the game's files are LZX-compressed, which its CAB reader understands.
"""
import base64, ctypes, ctypes.util, struct, zlib
from pathlib import Path

FRAMES = {4: 6, 1: 2, 3: 3, 17: 26, 22: 26, 46: 7, 50: 6, 113: 1, 21: 15, 49: 4, 2: 2}
UI = ["SpawnPoint", "SpawnBed", "MapDeath", "Heart", "Heart2", "Mana", "Inventory_Back", "Inventory_Back2", "Inventory_Back3", "Inventory_Back5",
      "Inventory_Back6", "Inventory_Back7", "Inventory_Back8", "Inventory_Back10", "Inventory_Back12", "Inventory_Back14", "Trash"]


def unpack(xnb):
    if not xnb[5] & 0x80: return xnb[10:]
    lib = ctypes.CDLL(ctypes.util.find_library("archive"))
    p = ctypes.c_void_p
    lib.archive_read_new.restype = p
    lib.archive_read_support_format_cab.argtypes = lib.archive_read_free.argtypes = [p]
    lib.archive_read_open_memory.argtypes = [p, ctypes.c_char_p, ctypes.c_size_t]
    lib.archive_read_next_header.argtypes = [p, ctypes.POINTER(p)]
    lib.archive_read_data.argtypes = [p, ctypes.c_char_p, ctypes.c_size_t]
    lib.archive_read_data.restype = ctypes.c_ssize_t
    size = left = struct.unpack_from("<I", xnb, 10)[0]
    at, blocks, count = 14, bytearray(), 0
    while left:
        out = 32768
        if xnb[at] == 0xFF: out = struct.unpack_from(">H", xnb, at + 1)[0]; at += 3
        n = struct.unpack_from(">H", xnb, at)[0]; at += 2
        blocks += struct.pack("<IHH", 0, n, out) + xnb[at:at + n]
        at += n; left -= out; count += 1
    name, start = b"texture\0", 44 + 16 + 8
    cab = (b"MSCF" + struct.pack("<IIIII", 0, start + len(blocks), 0, 44, 0) + struct.pack("<BBHHHHH", 3, 1, 1, 1, 0, 0, 0)
           + struct.pack("<IHH", start, count, 0x1003) + struct.pack("<IIHHHH", size, 0, 0, 0, 0, 0) + name + bytes(blocks))
    a, entry, out, buf = lib.archive_read_new(), p(), bytearray(), ctypes.create_string_buffer(1 << 20)
    lib.archive_read_support_format_cab(a)
    lib.archive_read_open_memory(a, cab, len(cab)); lib.archive_read_next_header(a, ctypes.byref(entry))
    while len(out) < size:
        n = lib.archive_read_data(a, buf, 1 << 20)
        if n <= 0: raise ValueError("damaged file")
        out += buf.raw[:n]
    lib.archive_read_free(a)
    return bytes(out)


class Reader:
    def __init__(self, path):
        self.b, self.o = unpack(Path(path).read_bytes()), 0
        for _ in range(self.count()): self.text(); self.o += 4
        self.count(); self.count()

    def count(self):
        value = shift = 0
        while True:
            c = self.b[self.o]; self.o += 1
            value |= (c & 127) << shift; shift += 7
            if c < 128: return value

    def text(self): n = self.count(); self.o += n; return self.b[self.o - n:self.o]

    def get(self, f):
        r = struct.unpack_from("<" + f, self.b, self.o); self.o += struct.calcsize("<" + f)
        return r[0] if len(r) == 1 else r

    def texture(self):
        kind, w, h, _, n = self.get("5I"); self.o += n
        return kind, w, h, self.b[self.o - n:self.o]


def png(w, h, stride, left, top, step, data):
    rows = bytearray()
    for y in range(max(1, h // step)):
        rows.append(0)
        for x in range(max(1, w // step)):
            i = ((top + y * step) * stride + left + x * step) * 4
            a = data[i + 3]
            rows += bytes(min(255, c * 255 // a) for c in data[i:i + 3]) + bytes([a]) if a else bytes(4)
    chunk = lambda t, d: struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    return base64.b64encode(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", max(1, w // step), max(1, h // step), 8, 6, 0, 0, 0))
                            + chunk(b"IDAT", zlib.compress(bytes(rows))) + chunk(b"IEND", b"")).decode()


def picture(content, group, id_):
    """The same cut-outs as SendIcon in Art.cs."""
    name = {"item": f"Item_{id_}", "buff": f"Buff_{id_}", "town": f"NPC_Head_{id_}", "boss": f"NPC_Head_Boss_{id_}", "npc": f"NPC_{id_}", "emote": "Extra_48",
            "bg": f"Background_{id_}", "under": f"Backgrounds/Underworld {id_}", "info": f"UI/InfoIcon_{id_}", "ui": UI[id_] if id_ < len(UI) else ""}[group]
    file = Path(content) / "Images" / (name + ".xnb")
    if not file.is_file(): return None
    _, w, h, data = Reader(file).texture()
    left = top = 0; cw, ch, step = w, h, 1
    if group == "npc": ch = h // FRAMES.get(id_, 1)
    if group == "emote": cw, ch = w // 8, h // 39; left, top = (cw, 0) if id_ == 1000 else (id_ % 4 * 2 * cw, (id_ // 4 + 1) * ch)
    if group == "under" or (group == "bg" and w > 64): step = 2
    return png(cw, ch, w, left, top, step, data)


def font(content):
    r = Reader(Path(content) / "Fonts" / "Mouse_Text.xnb")
    spacing, line = r.get("f"), r.get("i"); r.o += 1
    glyphs = []

    def items(f): r.count(); return [r.get(f) for _ in range(r.get("i"))]
    for _ in range(r.get("i")):
        r.count(); _, w, h, data = r.texture()
        boxes, pads = items("4i"), items("4i")
        r.count(); chars = []
        for _ in range(r.get("i")):
            n = 1 if r.b[r.o] < 128 else 2 if r.b[r.o] < 224 else 3
            chars.append(ord(r.b[r.o:r.o + n].decode())); r.o += n
        # Four bits of coverage per pixel at the start of each 4x4 block.
        alpha = lambda x, y: (data[(y // 4 * (w // 4) + x // 4) * 16 + y % 4 * 2 + x % 4 // 2] >> (x % 2 * 4) & 15) * 17
        for c, (x, y, gw, gh), pad, kern in zip(chars, boxes, pads, items("3f")):
            if c < 32 or c > 0x17F and not 0x2010 <= c <= 0x203A: continue
            glyphs.append([c, gw, gh, pad[0], pad[1], *kern, base64.b64encode(bytes(alpha(x + i, y + j) for j in range(gh) for i in range(gw))).decode()])
    return dict(line=line, spacing=spacing, glyphs=glyphs)
