#!/usr/bin/env python3
"""Extract files from a Godot 4 .pck (pack format 2/3, unencrypted) by path prefix.

usage: python3 tools/pck_extract.py GAME.pck OUT_DIR PREFIX [PREFIX...]
e.g.   python3 tools/pck_extract.py ".../SlayTheSpire2.pck" _userdata/game_loc localization/kor/ localization/eng/
Game data extracted this way is for local use only (keep it under the gitignored _userdata/).
"""
import os
import struct
import sys


def entries(f):
    magic, ver, _ma, _mi, _pa = struct.unpack("<4sIIII", f.read(20))
    if magic != b"GDPC":
        raise SystemExit("not a Godot pack")
    flags = 0
    if ver >= 2:
        flags, = struct.unpack("<I", f.read(4))
    base, = struct.unpack("<Q", f.read(8))
    if flags & 1:
        raise SystemExit("encrypted directory not supported")
    if ver >= 3:
        dir_off, = struct.unpack("<Q", f.read(8))
        f.seek(dir_off)
    else:
        f.read(16 * 4)
    count, = struct.unpack("<I", f.read(4))
    for _ in range(count):
        n, = struct.unpack("<I", f.read(4))
        path = f.read(n).rstrip(b"\0").decode("utf-8")
        off, size = struct.unpack("<QQ", f.read(16))
        f.read(16)  # md5
        fflags = struct.unpack("<I", f.read(4))[0] if ver >= 2 else 0
        if flags & 2:
            off += base
        yield path, off, size, fflags


def main():
    pck, out, prefixes = sys.argv[1], sys.argv[2], sys.argv[3:]
    n = 0
    with open(pck, "rb") as f:
        todo = [(p, o, s, fl) for p, o, s, fl in entries(f) if any(p.removeprefix("res://").startswith(x) for x in prefixes)]
        for path, off, size, fl in todo:
            if fl & 1:
                print("skip encrypted", path)
                continue
            f.seek(off)
            data = f.read(size)
            dst = os.path.join(out, path.removeprefix("res://"))
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            open(dst, "wb").write(data)
            n += 1
    print(f"extracted {n} files to {out}")


if __name__ == "__main__":
    main()
