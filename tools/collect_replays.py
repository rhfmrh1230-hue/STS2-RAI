#!/usr/bin/env python3
"""Collect Slay the Spire 2 combat replays while you play.

The game overwrites profile*/replays/latest.mcr at the end of every combat (and when quitting mid-combat).
This polls those files and keeps a copy of every distinct version in _userdata/replays/ (gitignored),
for validating the headless simulator against the real game (PROBE_MODE=replay) and later as training data.

Usage (from WSL, leave running while playing):
    python3 tools/collect_replays.py              # poll every 2 s
    python3 tools/collect_replays.py --once       # copy what's there now and exit
"""
import argparse
import glob
import hashlib
import os
import shutil
import sys
import time
from datetime import datetime

DEFAULT_GLOB = "/mnt/c/Users/*/AppData/Roaming/SlayTheSpire2/steam/*/profile*/replays/latest.mcr"
REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_OUT = os.path.join(REPO, "_userdata", "replays")


def digest(path: str) -> str:
    with open(path, "rb") as f:
        return hashlib.sha1(f.read()).hexdigest()[:12]


def known_digests(out_dir: str) -> set:
    return {name.rsplit("_", 1)[-1].removesuffix(".mcr") for name in os.listdir(out_dir) if name.endswith(".mcr")}


def collect(src_glob: str, out_dir: str, seen: set, last_mtime: dict) -> int:
    copied = 0
    for src in glob.glob(src_glob):
        try:
            mtime = os.path.getmtime(src)
        except OSError:
            continue
        if last_mtime.get(src) == mtime:
            continue
        time.sleep(0.5)  # let the game finish writing
        try:
            d = digest(src)
        except OSError:
            continue
        last_mtime[src] = mtime
        if d in seen:
            continue
        profile = os.path.basename(os.path.dirname(os.path.dirname(src)))
        stamp = datetime.fromtimestamp(mtime).strftime("%Y%m%d-%H%M%S")
        dst = os.path.join(out_dir, f"{stamp}_{profile}_{d}.mcr")
        shutil.copy2(src, dst)
        seen.add(d)
        copied += 1
        print(f"[{datetime.now():%H:%M:%S}] saved {os.path.basename(dst)} ({os.path.getsize(dst)} bytes)", flush=True)
    return copied


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--src", default=DEFAULT_GLOB, help="glob for the game's latest.mcr files")
    ap.add_argument("--out", default=DEFAULT_OUT, help="output directory")
    ap.add_argument("--interval", type=float, default=2.0, help="poll interval in seconds")
    ap.add_argument("--once", action="store_true", help="collect once and exit")
    args = ap.parse_args()

    os.makedirs(args.out, exist_ok=True)
    seen = known_digests(args.out)
    last_mtime: dict = {}
    if not glob.glob(args.src):
        print(f"warning: nothing matches {args.src} yet", file=sys.stderr)
    collect(args.src, args.out, seen, last_mtime)
    if args.once:
        return 0
    print(f"watching {args.src} -> {args.out} (Ctrl+C to stop)", flush=True)
    try:
        while True:
            time.sleep(args.interval)
            collect(args.src, args.out, seen, last_mtime)
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
