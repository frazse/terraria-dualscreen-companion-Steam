#!/usr/bin/env python3
"""A stand-in for the game bridge, for trying the panel without Terraria.

It sends the panel state packets with a small inventory, the way the bridge
does, and prints every request the panel sends back. Run the panel with the
same port and TERRARIADS_TOKEN, for example:

    TERRARIADS_TOKEN=0123456789abcdef python3 tests/fake_bridge.py --port 20700 &
    TERRARIADS_TOKEN=0123456789abcdef terrariads-panel --port 20700
"""
import argparse, json, os, socket, sys, time

parser = argparse.ArgumentParser()
parser.add_argument("--port", type=int, required=True, help="the panel's UDP port")
parser.add_argument("--seconds", type=float, default=6)
parser.add_argument("--zone", default="forest", help="environment reported for the backdrop")
parser.add_argument("--night", action="store_true")
parser.add_argument("--rain", action="store_true")
parser.add_argument("--deep", action="store_true")
args = parser.parse_args()
token = os.environ.get("TERRARIADS_TOKEN", "")
if len(token) < 16:
    sys.exit("TERRARIADS_TOKEN must be at least 16 characters")

def item(slot, type_, name, stack=1, rare=0, **extra):
    entry = dict(slot=slot, type=type_, name=name, stack=stack, rare=rare, favorite=False,
                 equip=False, use="", category=0, frames=1)
    entry.update(extra)
    return entry

inventory = [
    item(0, 3507, "Copper Shortsword", category=1), item(1, 3509, "Copper Pickaxe", category=2),
    item(2, 3506, "Copper Axe", category=2), item(3, 8, "Torch", 99, category=5),
    item(10, 9, "Wood", 250, category=5), item(11, 28, "Lesser Healing Potion", 5, 1, use="heal", category=4),
    item(12, 109, "Mana Crystal", 2, 2, use="upgrade"), item(13, 953, "Climbing Claws", 1, 1, equip=True, category=3),
    item(50, 72, "Silver Coin", 37),
]
sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
sock.bind(("127.0.0.1", 0))
sock.setblocking(False)
end = time.time() + args.seconds
health = 100
while time.time() < end:
    state = {"version": 1, "kind": "state", "token": token, "player": "Tester", "world": "Fake World",
             "worldId": "fake", "health": health, "maxHealth": 100, "mana": 20, "maxMana": 20, "defense": 4,
             "selected": 0, "hotbarControl": True, "inventoryControl": True, "equipControl": True,
             "trashControl": True, "chestControl": True, "craftControl": True, "itemActions":
             ["sort", "favorite", "drop", "split", "use", "stack_nearby"], "inventory": inventory,
             "buffs": [], "buffDetails": [], "info": [], "chestId": -1, "dead": False,
             "env": {"zone": args.zone, "day": not args.night, "rain": args.rain, "deep": args.deep}}
    sock.sendto(json.dumps(state).encode(), ("127.0.0.1", args.port))
    health = 100 if health < 100 else 92
    try:
        while True:
            data, _ = sock.recvfrom(65536)
            request = json.loads(data)
            if request.get("kind") != "map_view":
                print(json.dumps({k: v for k, v in request.items() if k != "token"}), flush=True)
    except BlockingIOError:
        pass
    time.sleep(0.25)
