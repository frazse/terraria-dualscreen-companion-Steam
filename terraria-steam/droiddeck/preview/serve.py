#!/usr/bin/env python3
"""Stands in for DroidDeck on a PC: serves the page and carries messages between it and the game.

  python3 preview/serve.py --sample      open http://127.0.0.1:8099/ and try it with a made-up world
  SAMPLE='{"chest": 1}' ...              start it with a chest open, or with "talk" or "shop" set to true
  DROIDDECK_COMPANION_TOKEN=x python3 preview/serve.py      wait for the real game on the link's port

Start the game's launcher with the same token, DROIDDECK_COMPANION_PORT and the env from companion.json.
"""
import argparse, art, base64, json, math, os, queue, socket, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TYPES = {".html": "text/html", ".js": "text/javascript", ".css": "text/css"}
BRIDGE = """(() => { const m = [], s = []; const d = window.droiddeck = { status: "waiting", info: {}, onMessage: f => m.push(f),
onStatus: f => { s.push(f); f(d.status); }, send: t => { fetch("/send", { method: "POST", body: t }); return d.status === "connected"; }, haptic() {} };
if (new URLSearchParams(location.search).has("hold")) new Image().src = "/hold";  // delays the load event for headless screenshots
const e = new EventSource("/events"); e.onmessage = v => { const [k, t] = JSON.parse(v.data);
if (k === "status") { d.status = t; s.forEach(f => f(t)); } else m.forEach(f => f(t)); }; })();"""
clients, lock, status, peer = [], threading.Lock(), "waiting", None


def publish(kind, text):
    global status
    with lock:
        if kind == "status": status = text
        for q in clients: q.put((kind, text))


class Page(BaseHTTPRequestHandler):
    def log_message(self, *_): pass

    def do_POST(self):
        text = self.rfile.read(int(self.headers["Content-Length"])).decode()
        if peer: peer(text)
        self.send_response(204); self.end_headers()

    def do_GET(self):
        path = self.path.split("?")[0]
        if path == "/events":
            q = queue.Queue()
            with lock:
                q.put(("status", status)); clients.append(q)
            self.send_response(200); self.send_header("Content-Type", "text/event-stream"); self.end_headers()
            try:
                while True:
                    self.wfile.write(b"data: " + json.dumps(q.get()).encode() + b"\n\n"); self.wfile.flush()
            except OSError:
                return
            finally:
                with lock: clients.remove(q)
        if path == "/hold":
            time.sleep(6); self.send_error(404); return
        if path == "/":
            self.send_response(302); self.send_header("Location", "/page/index.html"); self.end_headers(); return
        if path == "/droiddeck/bridge.js":
            body, kind = BRIDGE.encode(), "text/javascript"
        else:
            file = (ROOT / path.lstrip("/")).resolve()
            if not (file.is_file() and (ROOT / "page") in file.parents):
                self.send_error(404); return
            body, kind = file.read_bytes(), TYPES.get(file.suffix, "application/octet-stream")
        self.send_response(200); self.send_header("Content-Type", kind); self.send_header("Cache-Control", "no-store")
        self.end_headers(); self.wfile.write(body)


def listen(port, token):
    """Same rules as DroidDeck: one client at a time, whose first line must be the token."""
    global peer
    server = socket.create_server(("127.0.0.1", port))
    while True:
        publish("status", "waiting")
        conn, _ = server.accept()
        with conn, conn.makefile("rb") as lines:
            if lines.readline(4096).rstrip(b"\r\n").decode() != token:
                print("refused: wrong token", flush=True); continue
            print("connected", flush=True)
            peer = lambda text: conn.sendall(text.encode() + b"\n")
            publish("status", "connected")
            try:
                for line in lines: publish("message", line.decode().rstrip("\r\n"))
            except (OSError, ValueError) as e:
                print("link:", e, flush=True)
            peer = None
        print("closed", flush=True)


def item(type_, name, stack=1, rare=0, use="", equip=False):
    return dict(type=type_, name=name, stack=stack, rare=rare, use=use, equip=equip, favorite=False, category={3507: 1, 757: 1, 3509: 2, 3506: 2, 953: 3, 28: 4, 9: 5, 2: 5, 8: 5}.get(type_, 0), frames=1)


def sample():
    global peer
    bag = {0: item(3507, "Copper Shortsword"), 1: item(3509, "Copper Pickaxe"), 2: item(3506, "Copper Axe"), 3: item(8, "Torch", 99),
           4: item(28, "Lesser Healing Potion", 5, 1, "heal"), 10: item(9, "Wood", 250), 11: item(9, "Wood", 40), 12: item(109, "Mana Crystal", 2, 2, "upgrade"),
           13: item(953, "Climbing Claws", 1, 1, equip=True), 14: item(757, "Terra Blade", 1, 8), 30: item(2, "Dirt Block", 9999),
           50: item(73, "Gold Coin", 4), 51: item(72, "Silver Coin", 37), 54: item(40, "Wooden Arrow", 180)}
    armor = {0: item(89, "Copper Helmet", equip=True), 1: item(80, "Copper Chainmail", equip=True), 3: item(54, "Hermes Boots", 1, 1, equip=True),
             4: item(53, "Cloud in a Bottle", 1, 1, equip=True), 10: item(239, "Top Hat", 1, 1, equip=True)}
    dye, chest = {0: item(1007, "Red Dye", 1, 1)}, {i: item(20 + i, f"Chest thing {i}", 1 + i * 7, i % 5) for i in (0, 1, 2, 5, 11, 12, 23)}
    boxes = {"inventory": bag, "armor": armor, "dye": dye, "chest": chest}
    goods = [dict(slot=i, type=(88, 8, 28, 40, 87, 35, 282, 1786, 110, 42)[i % 10], name=f"Ware {i}", rare=i % 4, stack=0, price=(i + 1) * 1234, currency=-1, priceText="", frames=1) for i in range(14)]
    folk = [dict(npc=3, type=17, name="Alfred", role="Merchant", head=2), dict(npc=4, type=22, name="Jake", role="Guide", head=1)]
    recipes = [dict(recipe=i, type=t, name=n, stack=k, rare=r, times=x, frames=1) for i, (t, n, k, r, x) in enumerate(((88, "Goggles", 1, 1, 1), (8, "Torch", 3, 0, 40), (36, "Work Bench", 1, 0, 9), (24, "Wooden Sword", 1, 0, 12), (25, "Wooden Door", 1, 0, 6), (48, "Chest", 1, 0, 2), (40, "Wooden Arrow", 25, 0, 30), (28, "Lesser Healing Potion", 2, 1, 5), (31, "Bottle", 2, 0, 7), (35, "Iron Anvil", 1, 0, 1)))]
    hidden, misc = [False] * 10, {0: item(603, "Carrot", 1, 3), 4: item(84, "Grappling Hook", 1, 1)}
    boxes.update(miscEquips=misc, miscDyes={})

    def stats(type_):
        known = {757: dict(damage=85, style="melee", crit=0, useTime=16, knockback=6.5, value=1000000), 3507: dict(damage=5, style="melee", crit=4, useTime=11, knockback=4, value=350),
                 88: dict(defense=1, worn="head", value=5000), 28: dict(healLife=50, consumable=True, value=300), 953: dict(worn="accessory", material=True, value=50000)}
        return dict(dict(damage=0, style="", crit=0, useTime=0, knockback=0, defense=0, mana=0, healLife=0, healMana=0, pick=0, axe=0, hammer=0, fishing=0, bait=0, worn="",
                         vanity=False, ammo=False, places=type_ in (8, 9, 2), buff="", buffSeconds=0, material=type_ in (9, 23), consumable=type_ in (8, 9, 2), value=100), **known.get(type_, {}))
    s, inbox = {"selected": 0, "trash": None, "chest": -1, "talk": None, "shop": False, "loadout": 0, "seq": 0, "x": 2100, "paused": False, "hud": True, "said": ["Hello"], "zone": "forest", "layers": [], "day": True, "deep": False, "rain": False}, queue.Queue()
    peer = lambda text: inbox.put(json.loads(text))
    out = lambda **m: publish("message", json.dumps(dict(version=1, **m)))

    def picture(group, id_):
        """The real one with --art, else a coloured dot."""
        png = art.picture(ART, group, id_) if ART else None
        if not png:
            rgb = [(id_ * k) % 200 + 55 for k in (37, 91, 53)]
            data = b"".join(bytes(rgb + [255]) if (x - 7.5) ** 2 + (y - 7.5) ** 2 < 50 else bytes(4) for y in range(16) for x in range(16))
            png = art.png(16, 16, 16, 0, 0, 1, data)
        out(kind="icon", group=group, id=id_, png=png)

    W, H = 4200, 1200

    def color(x, y):
        """A made-up world: sky, hills, caves, and the far east unexplored."""
        if x > 3600 or not (0 <= x < W and 0 <= y < H): return bytes(3)
        ground = 330 + 40 * math.sin(x / 90) + 12 * math.sin(x / 17)
        if y < ground: return bytes((90, 140, 220))
        if y < ground + 5: return bytes((60, 170, 70))
        if math.sin(x / 23) * math.sin(y / 19) > .6: return bytes((50, 40, 40))
        return bytes((130, 100, 70) if y < 560 else (110, 110, 115))

    def send_map(m):
        """The same arithmetic as TrySendMap in Telemetry.cs."""
        over, cols, rows = m["mode"] == "overview", m["cols"], m["rows"]
        full = max(-(-W // cols), -(-H // rows)); step = full if over else min(full, max(1, m["step"]))
        sx, sy = (W, H) if over else (min(W, cols * step), min(H, rows * step))
        cx, cy = (s["x"], 340) if m["mode"] == "follow" else (m["centerX"], m["centerY"])
        left, top = (0, 0) if over else (max(0, min(W - sx, cx - sx // 2)), max(0, min(H - sy, cy - sy // 2)))
        d = max(1, -(-sx // (cols * 4)), -(-sy // (rows * 4))); dw, dh = -(-sx // d), -(-sy // d)
        w, h = min(cols, -(-sx // step)), min(rows, -(-sy // step))
        at = lambda origin, span, n: [origin + (2 * i + 1) * span // (2 * n) for i in range(n)]
        b64 = lambda xs, ys: base64.b64encode(b"".join(color(x, y) for y in ys for x in xs)).decode()
        out(kind="map", width=w, height=h, pixels=b64(at(left, sx, w), at(top, sy, h)), originX=left, originY=top, step=step, spanX=sx, spanY=sy,
            detailWidth=dw, detailHeight=dh, worldWidth=W, worldHeight=H, playerX=s["x"], playerY=340, seq=m["seq"], mode=m["mode"], generation=m["seq"], patchCount=1)
        xs, ys = at(left, sx, dw), at(top, sy, dh)
        for y in range(0, dh, 32):
            for x in range(0, dw, 32):
                out(kind="map_patch", patchX=x, patchY=y, width=len(xs[x:x + 32]), height=len(ys[y:y + 32]), pixels=b64(xs[x:x + 32], ys[y:y + 32]),
                    seq=m["seq"], generation=m["seq"], patchIndex=0)
        out(kind="map_npcs", npcs=[dict(kind="town", head=2, x=2060, y=330, name="Alfred"), dict(kind="boss", head=1, x=2140, y=300, name="Eye of Cthulhu", life=1800, lifeMax=2800),
            dict(kind="spawn", head=0, x=2095, y=335, name="World spawn"), dict(kind="death", head=0, x=1900, y=420, name="Last death")])

    def handle(m):
        kind, ok = m["kind"], True
        print({k: v for k, v in m.items() if k != "version"}, flush=True)
        if kind == "icons":
            for g in ("item", "buff", "town", "boss", "npc", "emote", "bg", "under", "info", "ui"):
                for i in m.get(g, ()): picture(g, i)
            return
        if kind == "font":
            if ART: out(kind="font", **art.font(ART))
            return
        if kind == "ui_sound": return
        if kind == "hud": s["hud"] = m["on"]; return
        if kind == "people_list": out(kind="people", requestId=m["requestId"], control=True, people=[dict(f, homeless=i == 1, homeX=0, homeY=0, pet=False, wanders=False) for i, f in enumerate(folk)]); return
        if kind == "housing": out(kind="housing_result", requestId=m["requestId"], action=m["action"], ok=m["action"] == "move", reason="", lines=["This is not valid housing: it is missing a light source."] if m["action"] == "check" else []); return
        if kind == "banner_list": out(kind="banners", requestId=m["requestId"], banners=[dict(banner=1, type=1615, count=3, name="Demon Eye Banner"), dict(banner=2, type=1616, count=1, name="Zombie Banner")]); return
        if kind == "item_search": out(kind="item_search", requestId=m["requestId"], text=m["text"], items=[dict(type=t, name=n) for t, n in ((88, "Goggles"), (75, "Fallen Star"))]); return
        if kind == "chat_log": out(kind="chat_log", requestId=m["requestId"], lines=[[dict(text="Alfred the Merchant has arrived!", color="#327dff")]] + [[dict(text="<You> ", color="#ffffff"), dict(text=t, color="#ffff00")] for t in s["said"]]); return
        if kind == "emote_list": out(kind="emotes", requestId=m["requestId"], groups=[dict(name="General", emotes=[dict(id=i, name="") for i in range(20)]), dict(name="Items", emotes=[dict(id=i, name="") for i in range(40, 60)])]); return
        if kind == "bestiary_list":
            rows = [(1, 1, 4, 57, "enemy", "Blue Slime", [0]), (2, 2, 4, 120, "enemy", "Demon Eye", [0, 1]), (3, 3, 2, 12, "enemy", "Zombie", [1]), (4, 4, 4, 2, "boss", "Eye of Cthulhu", [1]),
                    (46, 46, 4, 3, "critter", "Bunny", [0]), (17, 17, 4, 0, "town", "Merchant", [0]), (22, 22, 4, 0, "town", "Guide", [0]), (49, 49, 0, 0, "enemy", "", []), (50, 50, 0, 0, "boss", "", []), (21, 21, 3, 9, "enemy", "Skeleton", [2])]
            out(kind="bestiary", requestId=m["requestId"], page=0, more=False, known=8, total=10, habitats=["Surface", "Night Time", "Caverns"], entries=[[a, b, 1, u, k, c, n, h] for a, b, u, k, c, n, h in rows]); return
        if kind == "bestiary_entry":
            out(kind="bestiary_entry", requestId=m["requestId"], netId=m["netId"], unlock=4, name="", kills=57, category="enemy", rare=False, habitats=["Surface", "Day Time"], flavor="A slow, gelatinous creature.",
                stats=dict(life=25, damage=7, defense=2, knockback=.8, coins=25), drops=[dict(type=23, name="Gel", min=1, max=2, rate=1, caught=False), dict(type=1309, name="Slime Staff", min=1, max=1, rate=.0001, caught=False)]); return
        if kind == "map_view":
            if m["seq"] <= s["seq"]: print("map_view ignored: old seq", flush=True)
            elif m["active"]: send_map(m)
            s["seq"] = max(s["seq"], m["seq"]); return
        if kind == "map_tile": out(kind="map_tile", requestId=m["requestId"], x=m["x"], y=m["y"], explored=m["x"] <= 3600, name="Stone Block"); return
        if kind == "pause": s["paused"] = m["on"]; return
        if kind == "craft_list": out(kind="recipes", requestId=m["requestId"], recipes=recipes, truncated=False); return
        if kind == "recipe_details":
            out(kind="recipe_details", requestId=m["requestId"], name="", stack=1, stats=stats(m["type"]), requires="Requires: Work Bench", lines=[],
                ingredients=[dict(type=38, name="Lens", stack=2, have=6), dict(type=9, name="Wood", stack=10, have=290), dict(type=23, name="Gel", stack=3, have=0)]); return
        if kind == "recipe_lookup":
            row = lambda i: dict(recipe=i, type=(88, 24, 25, 36, 48)[i % 5], name=f"Result {i}", stack=1, ingredients="10 Wood, 3 Gel", requires="Requires: Work Bench")
            out(kind="recipe_lookup", requestId=m["requestId"], type=m["type"], makes=[row(1)], uses=[row(i) for i in range(2, 14)]); return
        if kind == "item_inspect":
            it = boxes.get(m["container"], {}).get(m["slot"], {})
            out(kind="item_details", requestId=m["requestId"], stats=stats(m["type"]), lines=["A line from the game about it"],
                prefix=[{"text": "+4% damage", "good": True}, {"text": "-5% speed", "good": False}] if it.get("type") == 757 else []); return
        if kind == "hotbar_select":
            s["selected"] = m["slot"]; out(kind="hotbar_result", requestId=m["requestId"], allowed=True); return
        if kind == "inventory_move":
            a, b = bag.pop(m["from"], None) if m["from"] != 59 else s["trash"], bag.pop(m["to"], None)
            if m["from"] == 59: s["trash"] = b
            elif b and b["type"] == a["type"]: a["stack"] += b["stack"]
            elif b: bag[m["from"]] = b
            bag[m["to"]] = a
        elif kind == "inventory_trash": s["trash"] = bag.pop(m["slot"])
        elif m.get("action") in ("drop", "use"): del bag[m["slot"]]
        elif kind == "inventory_equip": armor[5] = bag.pop(m["slot"])
        elif kind in ("equipment_unequip", "chest_take"): bag[min(set(range(50)) - set(bag))] = boxes[m.get("container", "chest")].pop(m["slot"])
        elif kind == "chest_store": chest[min(set(range(40)) - set(chest))] = bag.pop(m["slot"])
        elif kind == "equipment_extra" and m["action"] == "loadout": s["loadout"] = m["index"]
        elif kind == "equipment_extra" and m["action"] == "visibility": hidden[m["slot"]] ^= True
        elif kind == "talk":
            if m["action"] == "start": s["talk"] = next(f for f in folk if f["npc"] == m["npc"])
            elif m["action"] == "close": s["talk"], s["shop"] = None, False
            else: s["shop"] = m["button"] == 0
        elif kind == "chat_send": s["said"].append(m["text"])
        elif kind in ("craft", "shop_buy", "emote", "banner_claim"): pass
        elif kind == "shop_sell": del bag[m["slot"]]
        elif m.get("action") == "favorite": bag[m["slot"]]["favorite"] ^= True
        else: ok = False
        out(kind="inventory_result", requestId=m["requestId"], action=m.get("action", kind), ok=ok, reason="" if ok else "busy")

    publish("status", "connected")
    # Requests the sample can be started with, so a screenshot can show any tab.
    s.update(json.loads(os.environ.get("SAMPLE", "{}")))
    if s["talk"]: s["talk"] = folk[0]
    rows = lambda box: [dict(slot=k, **v) for k, v in box.items()]
    turn = 0
    while True:
        turn += 1
        more = {}
        if turn % 3 == 1:  # as in the game, the items come less often than the rest
            more = dict(misc=rows(misc), miscDyes=[], lockedSlots=[8, 9], equipment=rows(armor), dyes=rows(dye), hiddenAccessories=hidden, pet="shown", light="none", loadout=s["loadout"], loadouts=3)
            if s["chest"] != -1: more.update(chest=rows(chest), chestSize=40, chestName="")
        if s["talk"]:
            more["talk"] = dict(s["talk"], text="Sword beats paper! [c/FF0000:Get one] today.", shop=int(s["shop"]),
                                buttons=[dict(id=0, text="Shop", coins=0, kind="a"), dict(id=1, text="Heal", coins=1250, kind="b")])
            if s["shop"]: more["shop"] = dict(index=1, items=goods, money=43700)
        out(kind="state", worldId="sample", nearby=folk, townControl=True, chestControl=True, craftControl=True, chestId=s["chest"], pauseControl=True, paused=s["paused"],
            info=[dict(icon=0, name="Watch", text="7:30 AM"), dict(icon=4, name="Compass", text="350' East"), dict(icon=5, name="Depth Meter", text="40' Surface")],
            env=dict(zone=s["zone"], deep=s["deep"], day=s["day"], rain=s["rain"], snow=False, time=.4, lightning=0, surface=330, layers=s["layers"]), tileX=s["x"], tileY=340,
            hudControl=True, hudHidden=s["hud"], chatControl=True, emoteControl=True, bestiaryControl=True, bannerControl=True, **more, health=83, maxHealth=100, mana=14, maxMana=20, defense=4, selected=s["selected"], hotbarControl=True, inventoryControl=True,
            equipControl=True, trashControl=True, dead=False, itemActions=["sort", "stack_nearby", "chest_sort", "favorite", "drop", "split", "use"],
            buffDetails=[{"type": 5, "name": "Ironskin", "time": 290, "index": 0, "removable": True}, {"type": 11, "name": "Shine", "time": 45, "index": 1, "removable": True}], trash=[dict(slot=0, **s["trash"])] if s["trash"] else [],
            inventory=rows(bag))
        try: handle(inbox.get(timeout=.25))
        except queue.Empty: pass


p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
p.add_argument("--sample", action="store_true"); p.add_argument("--art", metavar="CONTENT", help="the Content folder of an installed Terraria, to show its own pictures and font")
p.add_argument("--http", type=int, default=8099)
a = p.parse_args()
ART = a.art
port = int(json.loads((ROOT / "companion.json").read_text())["link"]["listen"].rsplit(":", 1)[1])
token = os.environ.get("DROIDDECK_COMPANION_TOKEN", "")
if not a.sample and not token: p.error("set DROIDDECK_COMPANION_TOKEN to the value the game gets")
threading.Thread(target=sample if a.sample else listen, args=() if a.sample else (port, token), daemon=True).start()
print(f"http://127.0.0.1:{a.http}/  link port {port}", flush=True)
ThreadingHTTPServer(("127.0.0.1", a.http), Page).serve_forever()
