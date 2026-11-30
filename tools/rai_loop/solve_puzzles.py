#!/usr/bin/env python3
"""Boss / elite "puzzles": fights the search bot lost, replayed with different search methods (same run, same seed, same
entering HP; one attempt per method, no retries, nothing recorded as training data). Never uses test_eval / test /
sealed runs. Methods run one after another over all puzzles, cheapest first; results are appended as they finish, so the
script can be restarted. A "puzzle REPORT" line goes to the log after each method.
usage: (wrap in `taskset -c 0-7` to keep to 8 CPUs)
       solve_puzzles.py build   -> write puzzles.json from the recorded lost fights
       solve_puzzles.py run [--workers 8] [--methods a,b,...]"""
import argparse, collections, glob, json, os, shutil, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import loop

D = f"{loop.U}/puzzles/v1"
# the current simulator build (tools/server_setup.sh creates build_main); SIM_BUILD overrides
BUILD = os.environ.get("SIM_BUILD") or next((p for p in (f"{loop.U}/build_main/Sts2Sim.Probe.dll", f"{loop.U}/build_x3/Sts2Sim.Probe.dll")
                                             if os.path.exists(p)), f"{loop.U}/build_main/Sts2Sim.Probe.dll")
BANNED = ("test_eval", "test", "sealed40", "sealed_a10", "exam_hard40")
NET = {"r2tf": f"{loop.U}/loop/r2tf", "r6": f"{loop.AUTO}/r6/cand", "r9": f"{loop.AUTO}/r9/cand"}
METHODS = {  # name: (bot, net, extra env)
    "explore": ("explore", "r2tf", {"EXPLORE_SEC": "1200"}),        # Go-Explore archive search (new method)
    "explore3": ("explore", "r2tf", {"EXPLORE_SEC": "1200", "EXPLORE_PARETO": "1", "EXPLORE_WINSCORE": "1",  # + pruning, win value
                                    }),
    "explore2": ("explore", "r2tf", {"EXPLORE_SEC": "1200"}),  # + Test Subject forms
    "base": ("oracle10fnv", "r2tf", {}),                      # reproduces the loss (check)
    "w16": ("oracle16fnv", "r2tf", {}),
    "seed1": ("oracle10fnv", "r2tf", {"ORACLE_SEED": "1"}),
    "net_r6": ("oracle10fnv", "r6", {}),
    "net_r9": ("oracle10fnv", "r9", {}),
    "norules": ("oracle10fnv", "r2tf", {"ENC_RULES": "0"}),
    "seed2": ("oracle10fnv", "r2tf", {"ORACLE_SEED": "2"}),
    "w24": ("oracle24fnv", "r2tf", {}),
    "w48": ("oracle48fnv", "r2tf", {"COMBAT_MAX_SEC": "7200"}),
}


def lost_fights(source, split, dirs, why):
    out = {}
    for d in dirs:
        R, F = loop.gauntlet_results(d)
        for f in F:
            if f["run"] in R and f["bot"] != "skip" and not f["won"] and f["room"] in ("Elite", "Boss"):
                out[(f["run"], f["Floor"])] = {"source": source, "split": split, "run": f["run"], "floor": f["Floor"], "enc": f["enc"],
                                              "room": f["room"], "act": f["Act"], "enter": f["enter"], "maxHp": f["maxHp"],
                                              "humanDied": f["humanDied"], "humanLost": f["humanLost"], "lostBy": why}
    return list(out.values())


def build():
    banned = set().union(*(os.listdir(f"{loop.U}/splits/{s}") for s in BANNED if os.path.isdir(f"{loop.U}/splits/{s}")))
    P = (lost_fights("dev41", "dev41", [f"{loop.AUTO}/r6/champ_dev"], "r2tf width 10, first try")
         + lost_fights("loss_runs", "loss_check40", [f"{loop.U}/eval/loss_check40"], "r2tf widths 10,16,24")
         + lost_fights("train_runs", "train", glob.glob(f"{loop.AUTO}/r*/collect_gauntlet"), "that round's model, widths 10,16,24"))
    seen, keep = set(), []
    for p in P:
        f = f"{p['run']}.run"
        assert f not in banned, f"puzzle from a held-out run: {f}"
        assert os.path.exists(f"{loop.U}/splits/{p['split']}/{f}"), f
        if (p["run"], p["floor"]) not in seen:
            seen.add((p["run"], p["floor"])); keep.append(p)
    os.makedirs(D, exist_ok=True)
    json.dump(keep, open(f"{D}/puzzles.json", "w"), indent=1)
    print(len(keep), "puzzles", dict(collections.Counter(p["source"] for p in keep)), dict(collections.Counter(p["room"] for p in keep)))
    print(collections.Counter(p["enc"] for p in keep).most_common())


def result_of(out, floor):
    for line in open(out, errors="replace"):
        if line.startswith("GFIGHT "):
            f = json.loads(line[7:])
            if f["Floor"] == floor and f["bot"] != "skip":
                return f
    return None


def still_running(pids):
    n = 0
    for p in pids:
        try:
            n += b"Sts2Sim.Probe" in open(f"/proc/{p}/cmdline", "rb").read()
        except OSError:
            pass
    return n


def run(workers, names, reserve, only_open=False, human_won=False):
    P = json.load(open(f"{D}/puzzles.json"))
    if only_open:  # success target (user): every fight the human won; skip solved ones and fights the human died in
        old = [json.loads(l) for l in open(f"{D}/results.jsonl")] if os.path.exists(f"{D}/results.jsonl") else []
        solved = {(r["run"], r["floor"]) for r in old if r["won"] and r["method"] != "base"}
        P = [p for p in P if not p["humanDied"] and (p["run"], p["floor"]) not in solved]
    if human_won:
        P = [p for p in P if not p["humanDied"]]
    results = f"{D}/results.jsonl"
    done = set()
    if os.path.exists(results):
        done = {(r["method"], r["run"], r["floor"]) for r in map(json.loads, open(results))}
    todo = [(m, p) for m in names for p in P if (m, p["run"], p["floor"]) not in done]
    remaining = collections.Counter(m for m, _ in todo)
    running = []
    loop.logmd(f"puzzle run started: {len(P)} puzzles x {len(names)} methods ({len(todo)} attempts, {workers} workers): {', '.join(names)}")
    while todo or running:
        # `workers` is the total CPU budget; probes listed in --reserve count against it while they live
        while todo and len(running) < workers - still_running(reserve):
            m, p = todo.pop(0)
            bot, net, extra = METHODS[m]
            wd = f"{D}/attempts/{m}/{p['run']}_{p['floor']}"
            os.makedirs(f"{wd}/hist", exist_ok=True)
            shutil.copy(f"{loop.U}/splits/{p['split']}/{p['run']}.run", f"{wd}/hist/")
            env = dict(os.environ, PROBE_MODE="gauntlet", BOTS=bot, PROBE_BUILD="all", PROBE_HISTORY=f"{wd}/hist",
                       GAUNTLET_INDEPENDENT="1", GAUNTLET_ONLY_FLOOR=str(p["floor"]), ORACLE_ACT_BOSS_CONSERVE="0",
                       COMBAT_MAX_SEC="3600", **loop.net_env(NET[net]))
            env.update(extra)
            build = env.pop("_BUILD", BUILD)
            env.pop("TEACH_OUT", None)
            with open(f"{wd}/out.txt", "w") as o, open(f"{wd}/err.txt", "w") as e:
                proc = subprocess.Popen([loop.DOTNET, build], cwd=loop.ROOT, env=env, stdout=o, stderr=e, stdin=subprocess.DEVNULL)
            running.append((proc, m, p, wd, time.time()))
        time.sleep(3)
        for item in list(running):
            proc, m, p, wd, t0 = item
            limit = int(METHODS[m][2].get("COMBAT_MAX_SEC", 3600)) + 1800  # a spin inside the game code: kill
            if proc.poll() is None:
                if time.time() - t0 < limit:
                    continue
                proc.kill(); proc.wait()
            running.remove(item)
            f = result_of(f"{wd}/out.txt", p["floor"])
            rec = {"method": m, "run": p["run"], "floor": p["floor"], "enc": p["enc"], "source": p["source"], "sec": round(time.time() - t0),
                   "won": bool(f and f["won"]), "botLost": f and f["botLost"], "turns": f and f["Turns"],
                   "error": (f.get("Error") if f else "no result (crash or killed)")}
            xs = [json.loads(l[6:]) for l in open(f"{wd}/out.txt", errors="replace") if l.startswith("XSTAT ")]
            if xs:
                rec["xstat"] = xs[0]
            with open(results, "a") as out:
                out.write(json.dumps(rec) + "\n")
            remaining[m] -= 1
            if remaining[m] == 0:
                report(m, P)
    report(None, P)


def report(method, P):
    R = [json.loads(l) for l in open(f"{D}/results.jsonl")]
    if method:
        x = [r for r in R if r["method"] == method]
        loop.logmd(f"puzzle REPORT method {method}: solved {sum(r['won'] for r in x)}/{len(x)} (dev41 {sum(r['won'] for r in x if r['source'] == 'dev41')}, "
                   f"loss runs {sum(r['won'] for r in x if r['source'] == 'loss_runs')}, train {sum(r['won'] for r in x if r['source'] == 'train_runs')}), "
                   f"{sum(r['sec'] for r in x) / 3600:.1f} worker-hours, limit/crash {sum(bool(r['error']) for r in x)}")
        return
    solved = collections.defaultdict(set)
    for r in R:
        if r["won"] and r["method"] != "base":
            solved[(r["run"], r["floor"])].add(r["method"])
    left = [p["enc"] for p in P if (p["run"], p["floor"]) not in solved]
    loop.logmd(f"puzzle REPORT all methods done: {len(solved)}/{len(P)} puzzles solved by at least one method; unsolved: "
               f"{dict(collections.Counter(left).most_common())}")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("what", choices=["build", "run"]); ap.add_argument("--workers", type=int, default=8); ap.add_argument("--methods", default=",".join(METHODS))
    ap.add_argument("--open", action="store_true", help="only unsolved puzzles the human won")
    ap.add_argument("--human-won", action="store_true", help="all puzzles the human won")
    ap.add_argument("--reserve", default="", help="pids of other probes that share the worker budget")
    a = ap.parse_args()
    build() if a.what == "build" else run(a.workers, a.methods.split(","), [int(x) for x in a.reserve.split(",") if x], a.open, a.human_won)
