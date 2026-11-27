#!/usr/bin/env python3
"""Summarize a bench_bots.sh JSONL file: per bot vs the human on the same reconstructed fights."""
import collections
import json
import sys


def main(path: str) -> None:
    rows = [json.loads(l) for l in open(path) if l.strip()]
    by_bot = collections.defaultdict(list)
    for r in rows:
        by_bot[r["bot"]].append(r)
    if not rows:
        print("no results")
        return

    # human baseline from any bot's rows (same fights)
    fights = {r["scenario"]: r for r in rows}
    hum = list(fights.values())
    h_win = sum(not r["humanDied"] for r in hum) / len(hum)
    h_lost = sum(r["startHp"] - r["humanHpAfter"] for r in hum) / len(hum)
    print(f"fights: {len(hum)}   human: win {h_win:6.1%}  avg HP lost {h_lost:5.1f}")
    print(f"{'bot':<12}{'n':>5}{'win':>8}{'HP lost':>9}{'vs human':>10}{'>=human':>9}{'err':>5}{'ms/fight':>10}")
    for bot, rs in sorted(by_bot.items()):
        n = len(rs)
        win = sum(r["won"] for r in rs) / n
        lost = sum(r["startHp"] - (r["hp"] if r["won"] else 0) for r in rs) / n
        # paired: HP after the fight (death = 0) vs human HP after
        diff = sum((r["hp"] if r["won"] else 0) - (0 if r["humanDied"] else r["humanHpAfter"]) for r in rs) / n
        ge = sum((r["hp"] if r["won"] else 0) >= (0 if r["humanDied"] else r["humanHpAfter"]) for r in rs) / n
        err = sum(r["error"] is not None for r in rs)
        ms = sum(r["ms"] for r in rs) / n
        print(f"{bot:<12}{n:>5}{win:>8.1%}{lost:>9.1f}{diff:>+10.1f}{ge:>9.1%}{err:>5}{ms:>10.0f}")

    print("\nby room type (win% / avg HP lost):")
    rooms = sorted({r["room"] for r in rows})
    print(f"{'bot':<12}" + "".join(f"{rm:>20}" for rm in rooms))
    hum_by_room = collections.defaultdict(list)
    for r in hum:
        hum_by_room[r["room"]].append(r)
    line = f"{'human':<12}"
    for rm in rooms:
        rs = hum_by_room[rm]
        line += f"{sum(not r['humanDied'] for r in rs) / len(rs):>10.0%} {sum(r['startHp'] - r['humanHpAfter'] for r in rs) / len(rs):>8.1f}"
    print(line)
    for bot, rs in sorted(by_bot.items()):
        line = f"{bot:<12}"
        for rm in rooms:
            sub = [r for r in rs if r["room"] == rm]
            if not sub:
                line += f"{'-':>20}"
                continue
            w = sum(r["won"] for r in sub) / len(sub)
            l = sum(r["startHp"] - (r["hp"] if r["won"] else 0) for r in sub) / len(sub)
            line += f"{w:>10.0%} {l:>8.1f}"
        print(line)

    errs = collections.Counter(r["error"] for r in rows if r["error"])
    if errs:
        print("\nerrors:")
        for e, c in errs.most_common(8):
            print(f"  x{c} {e}")


if __name__ == "__main__":
    main(sys.argv[1])
