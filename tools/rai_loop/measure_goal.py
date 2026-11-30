#!/usr/bin/env python3
"""Goal-A measurement: a combat net on the test_eval runs (never trained on) with retries on, every fight from the
human's recorded HP. One pass gives both numbers: runs cleared with retries and cleared on the first try (per fight
firstWon). No training data is written. Uses the loop's job runner and config (build, bot, core cap).
usage: measure_goal.py --net DIR --name NAME --out DIR [--build DLL] [--workers 16] [--split DIR]"""
import argparse, os, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import loop


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--net", required=True); ap.add_argument("--name", required=True); ap.add_argument("--out", required=True)
    ap.add_argument("--build"); ap.add_argument("--workers", type=int, default=16); ap.add_argument("--split")
    ap.add_argument("--rooms", help="e.g. Elite,Boss (GAUNTLET_ROOMS)"); ap.add_argument("--label", default="goal-A")
    ap.add_argument("--retry", default="oracle16fnv,oracle24fnv", help="GAUNTLET_RETRY bots, e.g. explore")
    ap.add_argument("--env", action="append", default=[], help="extra KEY=VALUE for the probes")
    a = ap.parse_args()
    c = loop.cfg()
    split = a.split or f"{loop.U}/splits/test_eval"
    env = {"PROBE_MODE": "gauntlet", "BOTS": c["bot"], "PROBE_HISTORY": split, "PROBE_BUILD": "all",
           "GAUNTLET_INDEPENDENT": "1", "GAUNTLET_RETRY": a.retry, **loop.net_env(os.path.abspath(a.net)),
           **dict(kv.split("=", 1) for kv in a.env)}
    if a.rooms:
        env["GAUNTLET_ROOMS"] = a.rooms
    j = loop.job_new("goal", os.path.abspath(a.out), env, a.workers, "gauntlet",
                     build=os.path.abspath(a.build) if a.build else c["build"])
    total = loop.nruns(split)
    loop.logmd(f"{a.label} measurement started: {a.name} on {os.path.basename(split)} ({total} runs, retries on, {a.workers} workers)")
    marks = set()
    while True:
        loop.reap()
        loop.schedule([j], loop.cfg())
        done = loop.count_lines(j["dir"], "GAUNTLET ")
        for pct in (33, 66):
            if pct not in marks and done >= total * pct / 100:
                marks.add(pct)
                loop.logmd(f"{a.label} REPORT progress {pct}%: {done}/{total} runs")
        if loop.job_done(j):
            break
        time.sleep(20)
    loop.check_failed([j])
    R, F = loop.gauntlet_results(j["dir"])
    F = [f for f in F if f["run"] in R]
    first_lost_runs = {f["run"] for f in F if not f.get("firstWon", f["won"])}
    rooms = []
    for room in ("Monster", "Elite", "Boss"):
        fs = [f for f in F if f["room"] == room]
        rooms.append(f"{room} lost {sum(not f['won'] for f in fs)}/{len(fs)} (first try {sum(not f.get('firstWon', f['won']) for f in fs)})")
    won = [f for f in F if f["won"] and not f["humanDied"]]
    hw = [f for f in F if not f["humanDied"]]  # success target (user, 2026-11-30): win every fight the human won
    loop.logmd(f"{a.label} REPORT {a.name}: {len(R)}/{total} runs finished; cleared with retries {sum(r['cleared'] for r in R.values())}, "
               f"first try {len(R) - len(first_lost_runs)}; fights the human won: won {sum(f['won'] for f in hw)}/{len(hw)}; "
               f"{'; '.join(rooms)}; HP lost per won fight "
               f"{sum(f['botLost'] for f in won) / max(1, len(won)):.1f} vs human {sum(f['humanLost'] for f in won) / max(1, len(won)):.1f}")


if __name__ == "__main__":
    main()
