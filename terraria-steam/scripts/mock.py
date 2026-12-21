"""Send a synthetic snapshot to a locally running panel; no connection to Terraria."""
import argparse
import base64
import json
import os
import socket
import time

parser = argparse.ArgumentParser()
parser.add_argument("--port", type=int, required=True)
args = parser.parse_args()
token = os.environ["TERRARIADS_TOKEN"]
sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
items = [{"slot": i, "name": label, "stack": n, "rare": 0, "favorite": False}
         for i, label, n in [(0, "Test sword", 1), (1, "Test torch", 42), (10, "Test stone", 87)]]
state = dict(version=1, kind="state", token=token, player="Example", world="Mock data",
             health=80, maxHealth=100, mana=30, maxMana=40, defense=4,
             selected=0, dead=False, inventory=items, equipment=[], buffs=["Example buff"])
pixels = bytes(c for y in range(80) for x in range(96)
               for c in ((35, 38, 42) if y < 28 else (65 + (x % 8)*5, 85, 68)))
map_frame = dict(version=1, kind="map", token=token, width=96, height=80,
                 x=48, y=40, pixels=base64.b64encode(pixels).decode())
try:
    while True:
        for obj in (state, map_frame):
            sock.sendto(json.dumps(obj).encode(), ("127.0.0.1", args.port))
        time.sleep(0.5)
except KeyboardInterrupt:
    pass
