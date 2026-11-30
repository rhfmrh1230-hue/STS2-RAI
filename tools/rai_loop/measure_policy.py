#!/usr/bin/env python3
"""Policy-only scorecard: the combat net alone (BOTS=net, no search, no future knowledge, first try) - what the in-game
"next action" advice does. Every net plays the same fights (same runs, seeds, build), each from the human's recorded HP.
usage: measure_policy.py --out DIR [--build DLL] [--split DIR] [--workers 4] NAME=NETDIR [NAME=NETDIR ...]"""
import argparse, os, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import loop


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True); ap.add_argument("--build"); ap.add_argument("--split")
    ap.add_argument("--workers", type=int, default=4); ap.add_argument("nets", nargs="+")
    a = ap.parse_args()
    c = loop.cfg()
    split = a.split or f"{loop.U}/splits/dev41"
    build = os.path.abspath(a.build) if a.build else c["build"]
    jobs = {}
    for spec in a.nets:
        name, net = spec.split("=", 1)
        env = {"PROBE_MODE": "gauntlet", "BOTS": "net", "PROBE_HISTORY": split, "PROBE_BUILD": "all",
               "GAUNTLET_INDEPENDENT": "1", **loop.net_env(os.path.abspath(net))}
        jobs[name] = loop.job_new(f"policy_{name}", f"{os.path.abspath(a.out)}/{name}", env, a.workers, "gauntlet", build=build)
    while not all(loop.job_done(j) for j in jobs.values()):
        loop.reap()
        loop.schedule(list(jobs.values()), c, c["cores"] + 2)  # short runs: may sit on top of a full collection
        time.sleep(5)
    res = {}
    for name, j in jobs.items():
        loop.check_failed([j])
        R, F = loop.gauntlet_results(j["dir"])
        res[name] = (R, {(f["run"], f["Floor"]): f for f in F if f["run"] in R})
    runs = set.intersection(*(set(R) for R, _ in res.values()))
    keys = set.intersection(*(set(F) for _, F in res.values()))
    keys = [k for k in keys if k[0] in runs]
    both = [k for k in keys if all(F[k]["won"] for _, F in res.values())]
    for name, (R, F) in res.items():
        rooms = "; ".join(f"{room} lost {sum(not F[k]['won'] for k in keys if F[k]['room'] == room)}/"
                          f"{sum(F[k]['room'] == room for k in keys)}" for room in ("Monster", "Elite", "Boss"))
        limits = sum(str(F[k].get("Error") or "").startswith("limit") for k in keys)
        loop.logmd(f"policy-only REPORT {name} on {os.path.basename(split)} ({len(runs)} paired runs, {len(keys)} fights): cleared "
                   f"{sum(R[r]['cleared'] for r in runs)}; {rooms}; HP lost on fights all nets won "
                   f"{sum(F[k]['botLost'] for k in both)} ({len(both)} fights); limit hits {limits}")
    names = list(res)
    if len(names) == 2:
        A, B = res[names[0]][1], res[names[1]][1]
        loop.logmd(f"policy-only REPORT paired fights: only {names[0]} won {sum(A[k]['won'] and not B[k]['won'] for k in keys)}, "
                   f"only {names[1]} won {sum(B[k]['won'] and not A[k]['won'] for k in keys)}")


if __name__ == "__main__":
    main()
