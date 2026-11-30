#!/usr/bin/env python3
"""Build the Korean name table for the live overlay from the game's localization (extracted with tools/pck_extract.py
into _userdata/game_loc; game data stays local, never committed). Output: _userdata/live/names_ko.json, a flat map
internal id -> Korean title (cards, monsters, encounters, relics, potions, powers, events, ancients, event options)."""
import json, os

R = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
L = f"{R}/_userdata/game_loc/localization/kor"
out = {}


def load(name):
    p = f"{L}/{name}.json"
    return json.load(open(p, encoding="utf-8")) if os.path.exists(p) else {}


# later sources do not overwrite earlier ones (cards first: the overlay mostly shows cards)
for name, suffix in (("cards", ".title"), ("monsters", ".name"), ("encounters", ".title"), ("relics", ".title"),
                     ("potions", ".title"), ("powers", ".title"), ("characters", ".title"), ("events", ".title"), ("ancients", ".title")):
    for k, v in load(name).items():
        if not k.endswith(suffix) or not isinstance(v, str):
            continue
        key = k[: -len(suffix)]
        if "." in key and ".options." not in key:
            continue
        out.setdefault(key, v)
        if name == "powers" and key.endswith("_POWER"):
            out.setdefault(key[: -len("_POWER")], v)
os.makedirs(f"{R}/_userdata/live", exist_ok=True)
json.dump(out, open(f"{R}/_userdata/live/names_ko.json", "w", encoding="utf-8"), ensure_ascii=False)
print(len(out), "names")
