#!/usr/bin/env python3
"""Fixed train / test splits over the collected run histories (symlinks, nothing copied).

  test        ~12% of op.gg runs by a stable hash of the run id: NEVER used for training data
  test_eval   40 runs from test: highest ascension first, round-robin over characters (evaluated every round)
  dev41       the original 41-run eval set (already trained on; kept for continuity)
  train       everything else (op.gg + the user's v0.111.1 single-player runs), drawn in batches for data generation
usage: python3 tools/make_splits.py [--opgg _userdata/opgg_runs] [--user userdata/history] [--out _userdata/splits]
"""
import argparse, collections, json, os, random, zlib


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--opgg", default="_userdata/opgg_runs"); ap.add_argument("--user", default="userdata/history")
    ap.add_argument("--dev", default="_userdata/gauntlet_eval41"); ap.add_argument("--out", default="_userdata/splits")
    a = ap.parse_args()
    dev = set(os.listdir(a.dev)) if os.path.isdir(a.dev) else set()
    runs = []
    for d, src in [(a.opgg, "opgg"), (a.user, "user")]:
        for f in sorted(os.listdir(d)):
            if not f.endswith(".run") or (src == "opgg" and not f.startswith("opgg_")): continue
            r = json.load(open(os.path.join(d, f)))
            if r.get("build_id") != "v0.111.1" or len(r.get("players", [])) != 1 or r.get("was_abandoned"): continue
            # runs without the act-1 Neow ancient (no starting relic choice recorded) are excluded
            if r["map_point_history"][0][0]["map_point_type"] != "ancient": continue
            runs.append((f, os.path.abspath(os.path.join(d, f)), src, r["ascension"], r["players"][0]["character"].split(".")[-1]))
    sets = collections.defaultdict(list)
    for f, path, src, asc, ch in runs:
        if f in dev: sets["dev41"].append((f, path)); continue
        is_test = src == "opgg" and zlib.crc32(f.encode()) % 100 < 12
        sets["test" if is_test else "train"].append((f, path))
        if is_test: sets["_bych_" + ch].append((asc, f, path))
    # test_eval: highest ascension first, round-robin over characters, 40 runs
    rng = random.Random(0)
    queues = []
    for k in sorted(k for k in sets if k.startswith("_bych_")):
        xs = sets[k][:]; rng.shuffle(xs); xs.sort(key=lambda x: -x[0]); queues.append(xs)
    while len(sets["test_eval"]) < 40 and any(queues):
        for q in queues:
            if q and len(sets["test_eval"]) < 40: _, f, path = q.pop(0); sets["test_eval"].append((f, path))
    for name, items in sets.items():
        if name.startswith("_"): continue
        d = os.path.join(a.out, name)
        os.makedirs(d, exist_ok=True)
        for f in os.listdir(d): os.remove(os.path.join(d, f))
        for f, path in items: os.symlink(path, os.path.join(d, f))
        print(f"{name:10} {len(items)}")


if __name__ == "__main__":
    main()
