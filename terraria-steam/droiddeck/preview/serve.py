#!/usr/bin/env python3
"""Stands in for DroidDeck on a PC: serves the page and carries messages between it and the game.

  python3 preview/serve.py --sample      open http://127.0.0.1:8099/ and try it with a made-up inventory
  DROIDDECK_COMPANION_TOKEN=x python3 preview/serve.py      wait for the real game on the link's port

Start the game's launcher with the same token, DROIDDECK_COMPANION_PORT and the env from companion.json.
"""
import argparse, base64, json, os, queue, socket, threading, time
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
    return dict(type=type_, name=name, stack=stack, rare=rare, use=use, equip=equip, favorite=False, category=0, frames=1)


def sample():
    global peer
    bag = {0: item(3507, "Copper Shortsword"), 1: item(3509, "Copper Pickaxe"), 2: item(3506, "Copper Axe"), 3: item(8, "Torch", 99),
           4: item(28, "Lesser Healing Potion", 5, 1, "heal"), 10: item(9, "Wood", 250), 11: item(9, "Wood", 40), 12: item(109, "Mana Crystal", 2, 2, "upgrade"),
           13: item(953, "Climbing Claws", 1, 1, equip=True), 14: item(757, "Terra Blade", 1, 8), 30: item(2, "Dirt Block", 9999),
           50: item(73, "Gold Coin", 4), 51: item(72, "Silver Coin", 37), 54: item(40, "Wooden Arrow", 180)}
    s, inbox = {"selected": 0, "trash": None}, queue.Queue()
    peer = lambda text: inbox.put(json.loads(text))
    out = lambda **m: publish("message", json.dumps(dict(version=1, **m)))

    def picture(group, id_):
        rgb = [(id_ * k) % 200 + 55 for k in (37, 91, 53)]
        px = b"".join(bytes(rgb + [255]) if (x - 7.5) ** 2 + (y - 7.5) ** 2 < 50 else bytes(4) for y in range(16) for x in range(16))
        out(kind="icon", group=group, id=id_, width=16, height=16, pixels=base64.b64encode(px).decode())

    def handle(m):
        kind, ok = m["kind"], True
        print({k: v for k, v in m.items() if k != "version"}, flush=True)
        if kind == "icons":
            for g in ("item", "buff"):
                for i in m[g]: picture(g, i)
            return
        if kind == "item_inspect":
            out(kind="item_details", requestId=m["requestId"], damage=12, material=True, lines=["A line about the item", "Another line"],
                prefix=[{"text": "+4% damage", "good": True}, {"text": "-5% speed", "good": False}]); return
        if kind == "hotbar_select":
            s["selected"] = m["slot"]; out(kind="hotbar_result", requestId=m["requestId"], allowed=True); return
        if kind == "inventory_move":
            a, b = bag.pop(m["from"], None) if m["from"] != 59 else s["trash"], bag.pop(m["to"], None)
            if m["from"] == 59: s["trash"] = b
            elif b and b["type"] == a["type"]: a["stack"] += b["stack"]
            elif b: bag[m["from"]] = b
            bag[m["to"]] = a
        elif kind == "inventory_trash": s["trash"] = bag.pop(m["slot"])
        elif m.get("action") == "favorite": bag[m["slot"]]["favorite"] ^= True
        else: ok = False
        out(kind="inventory_result", requestId=m["requestId"], action=m.get("action", kind), ok=ok, reason="" if ok else "busy")

    publish("status", "connected")
    while True:
        out(kind="state", health=83, maxHealth=100, mana=14, maxMana=20, defense=4, selected=s["selected"], hotbarControl=True, inventoryControl=True,
            equipControl=True, trashControl=True, dead=False, itemActions=["sort", "stack_nearby", "favorite", "drop", "split", "use"],
            buffDetails=[{"type": 5, "name": "Ironskin"}, {"type": 11, "name": "Shine"}], trash=[dict(slot=0, **s["trash"])] if s["trash"] else [],
            inventory=[dict(slot=k, **v) for k, v in bag.items()])
        try: handle(inbox.get(timeout=.25))
        except queue.Empty: pass


p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
p.add_argument("--sample", action="store_true"); p.add_argument("--http", type=int, default=8099)
a = p.parse_args()
port = int(json.loads((ROOT / "companion.json").read_text())["link"]["listen"].rsplit(":", 1)[1])
token = os.environ.get("DROIDDECK_COMPANION_TOKEN", "")
if not a.sample and not token: p.error("set DROIDDECK_COMPANION_TOKEN to the value the game gets")
threading.Thread(target=sample if a.sample else listen, args=() if a.sample else (port, token), daemon=True).start()
print(f"http://127.0.0.1:{a.http}/  link port {port}", flush=True)
ThreadingHTTPServer(("127.0.0.1", a.http), Page).serve_forever()
