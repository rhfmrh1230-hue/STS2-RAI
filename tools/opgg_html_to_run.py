#!/usr/bin/env python3
"""Convert run-detail pages saved from op.gg (Slay the Spire 2 history detail, "Save page as" .html) into game-format
.run files the simulator reads (same schema as profile*/saves/history/*.run).

The detail page embeds the full run JSON (map_point_history, card choices, deck, seed) in its Next.js payload.
This only parses files you saved yourself; it does not download anything (op.gg's terms forbid automated collection
without permission).

usage: python3 tools/opgg_html_to_run.py OUT_DIR SAVED.html [SAVED2.html ...] [--build v0.111.1] [--all-results]
Keeps single-player standard runs of the given build (default v0.111.1), wins only unless --all-results.
"""
import argparse, json, os, re, sys


def runs_in_html(text):
    chunks = re.findall(r'self\.__next_f\.push\(\[1,"((?:[^"\\]|\\.)*)"\]\)', text)
    flight = "".join(json.loads('"' + c + '"') for c in chunks) if chunks else text
    dec = json.JSONDecoder()
    pos = 0
    while True:
        i = flight.find('"map_point_history"', pos)
        if i < 0: return
        depth, start = 0, None
        for j in range(i, -1, -1):  # enclosing '{' of the run object
            if flight[j] == "}": depth += 1
            elif flight[j] == "{":
                if depth == 0: start = j; break
                depth -= 1
        pos = i + 1
        if start is None: continue
        try:
            obj, _ = dec.raw_decode(flight[start:])
        except ValueError:
            continue
        if isinstance(obj, dict) and "seed" in obj and "players" in obj:
            yield obj


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out"); ap.add_argument("files", nargs="+")
    ap.add_argument("--build", default="v0.111.1"); ap.add_argument("--all-results", action="store_true")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    kept = skipped = 0
    for f in a.files:
        for r in runs_in_html(open(f, encoding="utf-8", errors="replace").read()):
            why = None
            if r.get("build_id") != a.build: why = f"build {r.get('build_id')}"
            elif len(r.get("players", [])) != 1: why = "multiplayer"
            elif r.get("game_mode") != "standard" or r.get("is_custom_game"): why = "not standard"
            elif r.get("was_abandoned"): why = "abandoned"
            elif not r.get("win") and not a.all_results: why = "loss"
            if why: skipped += 1; print(f"skip {os.path.basename(f)}: {why}"); continue
            # no account identifiers are kept: the run JSON itself only has player id 1
            name = f"opgg_{r.get('start_time', 0)}_{r['seed']}.run"
            json.dump(r, open(os.path.join(a.out, name), "w"))
            kept += 1
    print(f"kept {kept}, skipped {skipped} -> {a.out}")


if __name__ == "__main__":
    main()
