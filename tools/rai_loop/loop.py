#!/usr/bin/env python3
"""Endless learning loop for combat AND run choices (collect -> train -> evaluate -> adopt), resumable, all logged.

Two champions: the combat net C (oracle search uses it) and the run net P (out-of-combat choices).

Background, always on (run_teach_workers cores): PROBE_MODE=runteach, the same-seed choice teacher. It plays A10 runs
with P + oracle(C), and at sampled decision points (card reward, map, rest, ancient, upgrade, shop, event) forces each
of P's top candidates from the preceding checkpoint and plays on for a horizon; the best-scoring candidate is the label.
Labels go to _userdata/data/runteach/gen<G>/ (G changes whenever a champion changes, then the workers restart).

Each round K:
  1. collect   (combat) oracle(C) decisions on the TRAIN split: gauntlet runs + elite/boss fights, until a deadline;
               items collected in earlier rounds are skipped. Graceful stop by queue exhaustion.
  2. train     combat candidate: fine-tune C on the pool. run candidate (if enough new teacher labels): fine-tune P on
               human choices + teacher labels (tools/rai_loop/run_train.py).
  3. eval      combat candidate: gauntlet on dev41 (champion re-measured when needed).
               run candidate: A10 fixed-seed full runs (seeds RUN0_0..63) with oracle(C), champion P on the same seeds.
  4. decide    combat: more dev41 clears (or equal clears + more fights won). run: more A10 wins, or equal wins and
               mean floor >= champion + run_min_floor_gain.
  5. report    new champion(s): combat on test_eval (goal-1 metric, never used for decisions); A10 for the new pair
               (goal-2 metric).
Logs: _userdata/loop/auto/events.jsonl (machine), _userdata/loop/log.md ("[auto]" lines), _userdata/loop/status.md.
Config: _userdata/loop/auto/config.json (re-read every tick). State: _userdata/loop/auto/state.json.
usage: nohup setsid python3 tools/rai_loop/loop.py >> _userdata/loop/auto/daemon.log 2>&1 &
"""
import datetime as dt, glob, gzip, json, os, shutil, signal, subprocess, sys, time, zlib

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
U = f"{ROOT}/_userdata"
AUTO = f"{U}/loop/auto"
DOTNET = os.environ.get("DOTNET") or shutil.which("dotnet") or os.path.expanduser("~/.dotnet/dotnet")
PY = f"{ROOT}/.venv/bin/python"
BIG = 20000  # queue indices filled at stop (more than any job has items)

DEFAULT_CFG = {
    "cores": 16,
    "build": f"{U}/build_ss5/Sts2Sim.Probe.dll",         # combat jobs: encounter rules + independent-fight gauntlet + retries
    # gauntlet mode for evaluation and collection (2026-11-29 user): every fight from the human's HP, lost fights retried
    "gauntlet_env": {"GAUNTLET_INDEPENDENT": "1", "GAUNTLET_RETRY": "oracle16fnv,oracle24fnv"},   # collection
    "eval_gauntlet_env": {"GAUNTLET_INDEPENDENT": "1"},
    "hard_env": {"BOTS_RETRY": "oracle16fnv,oracle24fnv"},  # elite/boss collection: lost fights retried (user 2026-11-29)  # evaluation / probes: first try only (user 2026-11-29)
    "run_build": f"{U}/build_rt3/Sts2Sim.Probe.dll",     # run jobs (teacher, A10); HEAD + runteach
    "bot": "oracle10fnv",
    "vocab": f"{U}/data/teach_v1_feat/vocab.json",
    "collect_hours": 2.0,
    "collect_gauntlet_workers": 5,
    "collect_hard_workers": 5,
    "drain_max_min": 20,           # after a stop, wait at most this long for stragglers (their files join the next round)
    "base_data": [f"{U}/data/gauntlet_oracle_v1", f"{U}/data/hard_oracle_v2"],
    "train_epochs": 8, "train_lr": 1e-4, "train_hard_w": 1.0,
    "combat_arch": "tf",           # 2026-11-29 user decision: transformer for combat and run nets (no MLP comparison)
    "adopt_split": f"{U}/splits/dev41",
    "test_split": f"{U}/splits/test_eval",
    "adopt_min_clear_gain": 1,
    "adopt_rule": "not_worse",
    "eval_every": 3,               # evaluate (and possibly roll back) every N rounds; rounds in between adopt unconditionally     # not_worse: clears >= and fights won >= champion | better: + adopt_min_clear_gain
    "eval_max_runs": 20,           # stop the candidate's dev eval after this many runs (fixed longest-first order = same runs)
    "test_workers": 10,
    # run loop
    "run_teach_workers": 6,
    "run_teach": {"horizon": 10, "points": 4, "maxcand": 3, "asc": 10, "kinds": "card,rest,map,ancient,upgrade,shop,event"},
    "run_vocab": f"{U}/models/vocab_v2.json",
    "run_human_train": f"{U}/data/human_choices_v2/train.jsonl.gz",
    "run_human_test": f"{U}/data/human_choices_v2/test.jsonl.gz",
    "run_teach_w": 5.0, "run_epochs": 4, "run_lr": 1e-4,
    "run_min_new_labels": 100,     # train a run candidate only when this many new teacher labels arrived
    "a10": {"jobs": 8, "run_n": 8, "asc": 10, "seed_iter": 0},
    "run_min_floor_gain": 1.0,
    # env for every probe job: the act-final-boss "spend HP, keep potions" scoring was made for the live overlay only
    "probe_env": {"ORACLE_ACT_BOSS_CONSERVE": "0"},
    "pause": False,
}


# ---------------------------------------------------------------- utils
def now():
    return dt.datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def hm():
    return dt.datetime.now().strftime("%H:%M")


def cfg():
    c = json.loads(json.dumps(DEFAULT_CFG))
    p = f"{AUTO}/config.json"
    if os.path.exists(p):
        for k, v in json.load(open(p)).items():
            if isinstance(v, dict) and isinstance(c.get(k), dict):
                c[k].update(v)
            else:
                c[k] = v
    return c


def load_state():
    p = f"{AUTO}/state.json"
    return json.load(open(p)) if os.path.exists(p) else None


def save_state(s):
    tmp = f"{AUTO}/state.json.tmp"
    json.dump(s, open(tmp, "w"), indent=1)
    os.replace(tmp, f"{AUTO}/state.json")


def event(kind, **kw):
    rec = {"t": now(), "kind": kind, **kw}
    with open(f"{AUTO}/events.jsonl", "a") as f:
        f.write(json.dumps(rec) + "\n")
    print(json.dumps(rec), flush=True)


def logmd(line):
    with open(f"{U}/loop/log.md", "a") as f:
        f.write(f"{hm()} [auto] {line}\n")


def alive(pid):
    try:
        os.kill(pid, 0)
    except OSError:
        return False
    try:  # zombie = finished child not reaped yet
        return open(f"/proc/{pid}/stat").read().split(")")[-1].split()[0] != "Z"
    except OSError:
        return False


def probe_procs():
    n = 0
    for d in os.listdir("/proc"):
        if d.isdigit():
            try:
                if b"Sts2Sim.Probe.dll" in open(f"/proc/{d}/cmdline", "rb").read() and alive(int(d)):
                    n += 1
            except OSError:
                pass
    return n


def reap():
    try:
        while os.waitpid(-1, os.WNOHANG)[0] > 0:
            pass
    except ChildProcessError:
        pass


PREFIX = {"gauntlet": "GAUNTLET ", "bots": "RESULT ", "run": "RUNRESULT ", "runteach": "RTPOINT "}


def count_lines(outdir, prefix):
    n = 0
    for f in glob.glob(f"{outdir}/*.out"):
        with open(f, errors="replace") as fh:
            n += sum(1 for l in fh if l.startswith(prefix))
    return n


# ---------------------------------------------------------------- jobs (probe workers sharing a queue dir, or one static shard)
def job_new(name, d, env, max_workers, kind, deadline=None, build=None, single=False, stopfile=None):
    os.makedirs(f"{d}/queue", exist_ok=True)
    return {"name": name, "dir": d, "env": env, "max": max_workers, "kind": kind, "pids": [], "launched": 0,
            "exhausted": False, "stopped": False, "deadline": deadline, "started": now(), "build": build,
            "single": single, "stopfile": stopfile}


def shard_jobs(name, d, env, n, kind, build, stopfile=None):
    """n single-worker jobs with PROBE_SHARD k/n (modes whose work set depends on the shard, e.g. run / runteach)."""
    return [job_new(f"{name}_{k}", f"{d}/{k}", {**env, "PROBE_SHARD": f"{k}/{n}"}, 1, kind, build=build, single=True, stopfile=stopfile)
            for k in range(n)]


def job_alive(j):
    return [p for p in j["pids"] if alive(p)]


def job_launch(j, c):
    k = j["launched"]
    env = dict(os.environ, **c.get("probe_env", {}), **{k2: str(v) for k2, v in j["env"].items()}, PROBE_QUEUE=f"{j['dir']}/queue")
    if j["single"]:
        env.pop("PROBE_QUEUE")
    out = open(f"{j['dir']}/{k}.out", "w"); err = open(f"{j['dir']}/{k}.err", "w")
    p = subprocess.Popen([DOTNET, j.get("build") or c["build"]], cwd=ROOT, env=env, stdout=out, stderr=err, start_new_session=True)
    out.close(); err.close()
    j["pids"].append(p.pid); j["launched"] += 1
    if j["single"]:
        j["exhausted"] = True
    with open(f"{j['dir']}/pids", "a") as f:
        f.write(f"{p.pid}\n")


def job_stop(j):
    """Graceful stop: stop file (runteach), or record real claims then claim everything else (queue jobs)."""
    if j["stopped"]:
        return
    j["stopped"] = True; j["exhausted"] = True
    if j.get("stopfile"):
        open(j["stopfile"], "w").close()
        return
    if j["single"]:
        return
    q = f"{j['dir']}/queue"
    claimed = sorted(int(x) for x in os.listdir(q) if x.isdigit())
    open(f"{j['dir']}/claimed_at_stop.txt", "w").write("".join(f"{i}\n" for i in claimed))
    for i in range(BIG):
        if not os.path.exists(f"{q}/{i}"):
            open(f"{q}/{i}", "w").close()
    event("job_stop", job=j["name"], claimed=len(claimed))


def job_done(j):
    return j["exhausted"] and not job_alive(j)


def kill_stalled(j, c):
    """Combat workers print a line at every fight start (FSTART, builds with fight limits). One that has been silent for
    stall_min is spinning inside a fight: kill it, log which fight, and go on (its claimed item is dropped)."""
    if j["kind"] not in ("gauntlet", "bots") or j["single"]:
        return
    for k, p in enumerate(j["pids"]):
        out = f"{j['dir']}/{k}.out"
        if not alive(p) or not os.path.exists(out) or time.time() - os.path.getmtime(out) < c.get("stall_min", 40) * 60:
            continue
        starts = [l.strip() for l in open(out, errors="replace") if l.startswith("FSTART ")]
        if not starts:  # a build without fight-start lines: silence says nothing
            continue
        try:
            if b"Sts2Sim.Probe" not in open(f"/proc/{p}/cmdline", "rb").read():
                continue
            os.kill(p, signal.SIGKILL)
        except OSError:
            continue
        event("stall_kill", job=j["name"], pid=p, fight=starts[-1])
        logmd(f"STALL REPORT: {j['name']} worker {p} silent for {c.get('stall_min', 40)} min, killed; stuck on {starts[-1][7:]}")


def schedule(jobs, c, budget=None):
    """Top up workers of the listed jobs (in order) without exceeding the core budget."""
    cap = c["cores"] if budget is None else budget
    for j in jobs:
        kill_stalled(j, c)
        if j["stopped"] or j["exhausted"]:
            continue
        if any(not alive(p) for p in j["pids"]):  # a queue worker exited on its own: queue empty (or crash)
            j["exhausted"] = True
            continue
        while not j["exhausted"] and len(job_alive(j)) < j["max"] and probe_procs() < cap:
            job_launch(j, c); time.sleep(1)


def job_errors(j):
    bad = []
    for k in range(j["launched"]):
        e = f"{j['dir']}/{k}.err"
        if os.path.exists(e) and os.path.getsize(e) > 0:
            txt = open(e, errors="replace").read()
            if "Unhandled exception" in txt or "Exception:" in txt:
                bad.append(txt[-600:])
    return bad


def check_failed(jobs):
    for j in jobs:
        if job_done(j) and count_lines(j["dir"], PREFIX[j["kind"]]) == 0 and job_errors(j):
            raise RuntimeError(f"{j['name']} produced no results: {job_errors(j)[0]}")


# ---------------------------------------------------------------- metrics
def gauntlet_results(d):
    R, F = {}, []
    for f in glob.glob(f"{d}/*.out"):
        for l in open(f, errors="replace"):
            if l.startswith("GAUNTLET "):
                r = json.loads(l[9:]); R[r["run"]] = r
            elif l.startswith("GFIGHT "):
                F.append(json.loads(l[7:]))
    return R, F


def gauntlet_compare(cand_dir, champ_dir):
    (Rc, Fc), (Rb, Fb) = gauntlet_results(cand_dir), gauntlet_results(champ_dir)
    common = sorted(set(Rc) & set(Rb))
    def summ(R, F):
        rs = [R[r] for r in common]; fs = [f for f in F if f["run"] in common]; won = [f for f in fs if f["won"]]
        return {"cleared": sum(r["cleared"] for r in rs if r["humanWon"]), "human_won": sum(r["humanWon"] for r in rs),
                "survived": sum(r["survived"] for r in rs), "fights": sum(r["fights"] for r in rs),
                "hp_lost_per_won": round(sum(f["botLost"] for f in won) / max(1, len(won)), 2)}
    kc = {(f["run"], f["Floor"]): f for f in Fc if f["run"] in common}
    kb = {(f["run"], f["Floor"]): f for f in Fb if f["run"] in common}
    pk = [k for k in kc if k in kb]
    both = [k for k in pk if kc[k]["won"] and kb[k]["won"]]
    return {"paired_runs": len(common), "cand": summ(Rc, Fc), "champ": summ(Rb, Fb),
            "paired_fights": len(pk), "fights_won": [sum(kc[k]["won"] for k in pk), sum(kb[k]["won"] for k in pk)],
            "hp_lost_both_won": [sum(kc[k]["botLost"] for k in both), sum(kb[k]["botLost"] for k in both)]}


def a10_runs(d):
    rs = {}
    for f in glob.glob(f"{d}/*/*.out") + glob.glob(f"{d}/*.out"):
        for l in open(f, errors="replace"):
            if l.startswith("RUNRESULT "):
                r = json.loads(l[10:]); rs[r["run"]] = r
    return rs


def a10_summary(rs):
    rs = list(rs.values()) if isinstance(rs, dict) else rs
    n = max(1, len(rs))
    return {"runs": len(rs), "wins": sum(r["Won"] for r in rs), "errors": sum(r["Error"] is not None for r in rs),
            "avg_floor": round(sum(r["Floor"] for r in rs) / n, 2), "act2": round(sum(r["Act"] >= 2 for r in rs) / n, 3),
            "act3": round(sum(r["Act"] >= 3 for r in rs) / n, 3),
            "combat_win": round(sum(r["CombatsWon"] for r in rs) / max(1, sum(r["Combats"] for r in rs)), 3)}


def a10_compare(cand_dir, champ_dir):
    a, b = a10_runs(cand_dir), a10_runs(champ_dir)
    common = sorted(set(a) & set(b))
    diffs = [a[k]["Floor"] - b[k]["Floor"] for k in common]
    m = sum(diffs) / max(1, len(diffs))
    sd = (sum((x - m) ** 2 for x in diffs) / max(1, len(diffs) - 1)) ** 0.5 if len(diffs) > 1 else 0
    return {"paired": len(common), "cand": a10_summary([a[k] for k in common]), "champ": a10_summary([b[k] for k in common]),
            "floor_gain": round(m, 2), "floor_gain_se": round(sd / max(1, len(diffs)) ** 0.5, 2),
            "better_runs": sum(x > 0 for x in diffs), "worse_runs": sum(x < 0 for x in diffs)}


# ---------------------------------------------------------------- helpers
def net_env(net):
    return {"NET_MODEL": f"{net}/policy.onnx", "VALUE_MODEL": f"{net}/value.onnx"}


def cur(s):
    """The model rounds build on: the latest candidate (adopted without evaluation between evaluation rounds)."""
    return s.get("latest") or s["champion"]


def rdir(s):
    return f"{AUTO}/r{s['round']}"


def prefill(j, claimed_file):
    if os.path.exists(claimed_file):
        for l in open(claimed_file):
            if l.strip():
                open(f"{j['dir']}/queue/{l.strip()}", "w").close()


def merge_claims(j, claimed_file):
    old = set(l.strip() for l in open(claimed_file)) if os.path.exists(claimed_file) else set()
    new = set(l.strip() for l in open(f"{j['dir']}/claimed_at_stop.txt"))
    open(claimed_file, "w").write("".join(f"{i}\n" for i in sorted((old | new) - {""}, key=int)))


def a10_key(s, c, run_net=None):
    rn = run_net or s["run_champion"]
    return f"{rn['name']}|{s['champion']['name']}|{os.path.basename(os.path.dirname(c['run_build']))}"


def a10_jobs(name, d, s, c, run_net):
    a = c["a10"]
    env = {"PROBE_MODE": "run", "RUN_N": a["run_n"], "RUN_ASC": a["asc"], "RUN_POLICY": "net", "RUN_MODEL": run_net["onnx"],
           "RUN_COMBAT": c["bot"], "RUN_T": 0, "SP_ITER": a["seed_iter"], **net_env(s["champion"]["dir"])}
    return shard_jobs(name, d, env, a["jobs"], "run", c["run_build"])


def gauntlet_job(name, d, net, split, c, workers, extra=None):
    return job_new(name, d, {"PROBE_MODE": "gauntlet", "BOTS": c["bot"], "PROBE_HISTORY": split, "PROBE_BUILD": "all",
                             **c.get("eval_gauntlet_env", {}), **(extra or {}), **net_env(net)}, workers, "gauntlet")


def nruns(split):
    return len(glob.glob(f"{split}/*.run"))


def stage_budget(c, s):
    """Core cap for stage jobs: all cores minus the teacher slots not running yet (running ones are already counted)."""
    running = sum(len(job_alive(j)) for j in s["teach"]["jobs"]) if s.get("teach") else 0
    return c["cores"] - max(0, c["run_teach_workers"] - running)


# ---------------------------------------------------------------- background: same-seed run-choice teacher
def teach_dir(s):
    return f"{U}/data/runteach/gen{s['teach_gen']}"


def background(s, c):
    g = s.setdefault("teach", None)
    want = (s["run_champion"]["name"], s["champion"]["name"])
    if g and tuple(g["for"]) != want:  # a champion changed: stop this generation, start a new one with the new nets
        for j in g["jobs"]:
            job_stop(j)
        logmd(f"run teacher generation {s['teach_gen']} stopping (champions changed to run {want[0]}, combat {want[1]})")
        s.setdefault("teach_old", []).extend(g["jobs"]); g = None
    if g is None and c["run_teach_workers"] > 0:
        s["teach_gen"] = s.get("teach_gen", 0) + 1
        d = f"{AUTO}/teach/gen{s['teach_gen']}"; os.makedirs(d, exist_ok=True)
        t = c["run_teach"]
        env = {"PROBE_MODE": "runteach", "RUN_N": 1000, "RUN_ASC": t["asc"], "SP_ITER": 1000 + s["teach_gen"],
               "RT_HORIZON": t["horizon"], "RT_POINTS": t["points"], "RT_MAXCAND": t["maxcand"], "RT_KINDS": t["kinds"],
               "RT_OUT": teach_dir(s), "RT_STOP": f"{d}/STOP", "RUN_MODEL": s["run_champion"]["onnx"], "RUN_COMBAT": c["bot"],
               **net_env(s["champion"]["dir"])}
        g = s["teach"] = {"for": list(want), "jobs": shard_jobs("teach", d, env, c["run_teach_workers"], "runteach", c["run_build"], f"{d}/STOP")}
        event("teach_start", gen=s["teach_gen"], run=want[0], combat=want[1], workers=c["run_teach_workers"])
        logmd(f"run teacher generation {s['teach_gen']} started (run net {want[0]}, combat {want[1]}, {c['run_teach_workers']} workers, "
              f"horizon {t['horizon']} floors, {t['points']} points/run, top-{t['maxcand']} candidates)")
    if g:
        # a teacher worker that ended (error / RUN_N done) is relaunched as a new shard set only on the next generation;
        # here only start the ones not launched yet (cores permitting, they come first)
        schedule(g["jobs"], c)


def teach_labels(dirs=None):
    n = 0
    for f in glob.glob(f"{U}/data/runteach/gen*/*.jsonl"):
        with open(f, errors="replace") as fh:
            n += sum(1 for l in fh if l.endswith("}\n"))
    return n


# ---------------------------------------------------------------- stages
def stage_baseline(s, c):
    """Measure the champion on the adoption set and the test set with the current build / gauntlet mode (all cores)."""
    R = f"{AUTO}/baseline"; champ = s["champion"]
    if "baseline" not in s["jobs"]:
        half = c["cores"] // 2
        s["jobs"]["baseline"] = [gauntlet_job("base_dev", f"{R}/dev", champ["dir"], c["adopt_split"], c, half),
                                 gauntlet_job("base_test", f"{R}/test", champ["dir"], c["test_split"], c, c["cores"] - half)]
        event("stage_start", stage="baseline", champion=champ["name"], env=c.get("gauntlet_env"))
        logmd(f"baseline: champion {champ['name']} on {os.path.basename(c['adopt_split'])} (first {c['eval_max_runs']} runs) and "
              f"{os.path.basename(c['test_split'])}, build {os.path.basename(os.path.dirname(c['build']))}, gauntlet {c.get('gauntlet_env')}")
    s["bg_baseline"] = s["jobs"].pop("baseline")
    return True  # runs in the background (finish_baseline); collection starts at once


def finish_baseline(s, c):
    jobs = s.get("bg_baseline")
    if not jobs:
        return
    dev = jobs[0]
    if not dev["stopped"] and count_lines(dev["dir"], "GAUNTLET ") >= c["eval_max_runs"]:
        job_stop(dev)
    schedule(jobs, c)
    check_failed(jobs)
    champ = s["champion"]
    if all(job_done(j) for j in jobs):
        champ["dev_dir"], champ["dev_build"] = dev["dir"], c["build"]
        s["test_ref"] = jobs[1]["dir"]
        for name, d in (("dev", dev["dir"]), ("test", jobs[1]["dir"])):
            m = gauntlet_compare(d, d)["cand"]
            fights = [f for f in gauntlet_results(d)[1]]
            event("baseline", split=name, champion=champ["name"], **m)
            logmd(f"BASELINE {champ['name']} {name}: cleared {m['cleared']}/{m['human_won']}, fights won {m['survived']}/{m['fights']} "
                  f"(first try {sum(f.get('firstWon', f['won']) for f in fights)}), HP lost/won fight {m['hp_lost_per_won']}")
        s.pop("bg_baseline")


def flipped_pairs(jobs):
    """Fights lost on the first try and won by a retry: the same start with a failing and a winning line."""
    n = 0
    for j in jobs:
        for f in glob.glob(f"{j['dir']}/*.out"):
            for l in open(f, errors="replace"):
                for pref in ("RESULT ", "GFIGHT "):
                    if l.startswith(pref):
                        try:
                            r = json.loads(l[len(pref):])
                        except json.JSONDecodeError:
                            continue
                        n += bool(r.get("won")) and r.get("firstWon") is False
    return n


def stage_collect(s, c):
    R = rdir(s); champ = cur(s)["dir"]
    if "collect" not in s["jobs"]:
        s["collect_deadline"] = (dt.datetime.now() + dt.timedelta(hours=3 * c["collect_hours"])).strftime("%Y-%m-%d %H:%M:%S")
        s["collect_wmin"] = 0; s.pop("collect_tick", None)
        g = job_new("collect_gauntlet", f"{R}/collect_gauntlet",
                    {"PROBE_MODE": "gauntlet", "BOTS": c["bot"], "PROBE_HISTORY": f"{U}/splits/train", "PROBE_BUILD": "all",
                     **c.get("gauntlet_env", {}), "TEACH_OUT": f"{U}/data/auto_r{s['round']}_gauntlet", **net_env(champ)},
                    c["collect_gauntlet_workers"], "gauntlet")
        h = job_new("collect_hard", f"{R}/collect_hard",
                    {"PROBE_MODE": "bots", "BOTS": c["bot"], "PROBE_HARD": 1, "PROBE_ORDER": "random", "PROBE_BUILD": "all",
                     "PROBE_HISTORY": f"{U}/splits/train", "TEACH_OUT": f"{U}/data/auto_r{s['round']}_hard", **c.get("hard_env", {}), **net_env(champ)},
                    c["collect_hard_workers"], "bots")
        prefill(g, f"{AUTO}/claimed_gauntlet.txt"); prefill(h, f"{AUTO}/claimed_hard.txt")
        s["jobs"]["collect"] = [g, h]
        event("stage_start", round=s["round"], stage="collect", deadline=s["collect_deadline"], model=cur(s)["name"])
        logmd(f"r{s['round']} collect started (model {cur(s)['name']}, until {s['collect_deadline'][11:16]}): "
              f"gauntlet train runs x{g['max']} + elite/boss x{h['max']} workers")
    jobs = s["jobs"]["collect"]
    if all(j["stopped"] for j in jobs):
        return drain(s, c, jobs, "collect")
    # stop after collect_hours x (collect workers) worker-hours of collection (cores shared with background jobs),
    # or at the hard deadline (3 x collect_hours)
    t = time.time()
    alive_n = sum(len(job_alive(j)) for j in jobs)
    s["collect_wmin"] = s.get("collect_wmin", 0) + alive_n * (t - s.get("collect_tick", t)) / 60
    s["collect_tick"] = t
    target = c["collect_hours"] * 60 * (c["collect_gauntlet_workers"] + c["collect_hard_workers"])
    if s["collect_wmin"] >= target or now() >= s["collect_deadline"]:
        for j in jobs:
            job_stop(j)
        for j in jobs:
            if os.path.exists(f"{j['dir']}/claimed_at_stop.txt"):
                merge_claims(j, f"{AUTO}/claimed_{'gauntlet' if j['kind'] == 'gauntlet' else 'hard'}.txt")
        s["stop_time"] = now()
        logmd(f"r{s['round']} collect stop after {s['collect_wmin'] / 60:.1f} worker-hours: gauntlet {count_lines(jobs[0]['dir'], 'GAUNTLET ')} runs, "
              f"elite/boss {sum(count_lines(j['dir'], 'RESULT ') for j in jobs[1:])} fights; teacher labels so far {teach_labels()}; draining")
        logmd(f"r{s['round']} collect stop pairs: {flipped_pairs(jobs)} fights lost on the first try and won by a retry, in "
              f"{s['collect_wmin'] / 60:.1f} worker-hours")
        return False
    schedule(jobs, c, stage_budget(c, s))
    return False


def stage_attach(s, c):
    """Round 1 only: an externally started collection job (hardgen_v3) is the collect stage."""
    a = s["attach"]
    if "collect" not in s["jobs"]:
        s["jobs"]["collect"] = [{"name": "attached_" + os.path.basename(a["dir"]), "dir": a["dir"], "env": {}, "max": 0, "kind": "bots",
                                 "pids": [int(x) for x in open(f"{a['dir']}/pids").read().split()], "launched": 0, "exhausted": True,
                                 "stopped": False, "deadline": a["deadline"], "started": now(), "build": None, "single": False, "stopfile": None}]
    j = s["jobs"]["collect"]
    if j[0]["stopped"]:
        return drain(s, c, j, "collect")
    if now() >= a["deadline"] or not job_alive(j[0]):
        job_stop(j[0])
        merge_claims(j[0], f"{AUTO}/claimed_hard.txt")
        s["stop_time"] = now()
        logmd(f"r{s['round']} attached collection {os.path.basename(a['dir'])} stopped at {count_lines(a['dir'], 'RESULT ')} fights; draining")
    return False


def drain(s, c, jobs, stage):
    left = sum(len(job_alive(j)) for j in jobs)
    waited = (dt.datetime.now() - dt.datetime.strptime(s["stop_time"], "%Y-%m-%d %H:%M:%S")).total_seconds() / 60
    if left == 0 or waited >= c["drain_max_min"]:
        s["stragglers"] = [p for j in jobs for p in job_alive(j)]
        event("stage_done", round=s["round"], stage=stage, stragglers=len(s["stragglers"]))
        if s["stragglers"]:
            logmd(f"r{s['round']} {len(s['stragglers'])} workers still on long items after {c['drain_max_min']} min; "
                  f"proceeding without their files (they join the next round's pool)")
        return True
    return False


def round_data(s):
    if s.get("attach"):
        return [s["attach"]["data"]]
    return [d for d in (f"{U}/data/auto_r{s['round']}_gauntlet", f"{U}/data/auto_r{s['round']}_hard") if os.path.isdir(d)]


def closed_files(dirs):
    """Data files whose writer is no longer running (file names end in _<pid>.jsonl.gz)."""
    out = []
    for d in dirs:
        for f in sorted(glob.glob(f"{d}/*.jsonl.gz")):
            pid = os.path.basename(f).split("_")[-1].split(".")[0]
            if (pid.isdigit() and alive(int(pid))) or os.path.getsize(f) == 0:
                continue
            out.append(f)
    return out


CURSES = ("DISINTEGRATION", "MIND_ROT", "SLOTH", "WASTE_AWAY")


def drop_illegal_fights(snap):
    """Remove (from the snapshot copy only) every fight containing an empty answer to the Knowledge Demon's forced curse
    choice: data recorded before 2026-11-29, when the simulator allowed skipping it. The whole fight is dropped because
    its play and its win/HP labels assumed no curse."""
    vocab = json.load(open(f"{U}/data/teach_v1_feat/vocab.json"))["cards"]
    curses = {vocab[n] for n in CURSES}
    total = {"records": 0, "fights": 0}
    for path in glob.glob(f"{snap}/*/*.jsonl.gz"):
        lines = []
        try:
            with gzip.open(path, "rt") as f:
                for line in f:
                    lines.append(line)
        except (EOFError, OSError, zlib.error):
            pass  # truncated tail of a file whose writer was killed
        bad, recs = set(), []
        for line in lines:
            try:
                r = json.loads(line)
            except json.JSONDecodeError:
                continue
            recs.append((r.get("cid"), line))
            st = r.get("s", {})
            sel = st.get("sel")
            if sel and len(sel["opts"]) == 2 and set(sel["opts"]) <= curses and len(st["cands"][r["a"]]) <= 4:
                bad.add(r.get("cid"))
        keep = [line for cid, line in recs if cid not in bad]
        total["records"] += len(recs) - len(keep)
        total["fights"] += len(bad)
        with gzip.open(path, "wt") as f:
            f.writelines(keep)
    return total


def drop_turnskip_records(snap, pool, old_dirs, cands_end=1, cands_play=0):
    """Data recorded before the 2026-11-29 turn-skip fix (OracleBot ended a second turn when a plan ended with EndTurn):
    drop the suspect decisions only - 'end turn' right after 'end turn' while a card was playable (the bug cannot be told
    apart from a deliberate do-nothing turn, so this is a superset). The rest of the fight stays: dropping whole attempts
    removed most lost fights and left the value net with 99.5% wins to learn from (r4, first training). Applies only to
    the listed pre-fix data folders; snapshot copies only."""
    total = {"records": 0}
    for i, d in enumerate(pool):
        if os.path.basename(d) not in old_dirs:
            continue
        for path in glob.glob(f"{snap}/{i}/*.jsonl.gz"):
            keep, prev = [], None
            try:
                with gzip.open(path, "rt") as f:
                    for line in f:
                        try:
                            r = json.loads(line)
                        except json.JSONDecodeError:
                            continue
                        cands = r["s"]["cands"]
                        end = cands[r["a"]][0] == cands_end
                        cont = prev is not None and prev[0] == r["cid"] and r["t"] == prev[1] + 1
                        if cont and end and prev[2] and any(x[0] == cands_play for x in cands):
                            total["records"] += 1
                        else:
                            keep.append(line)
                        prev = (r["cid"], r["t"], end)
            except (EOFError, OSError, zlib.error):
                pass
            with gzip.open(path, "wt") as f:
                f.writelines(keep)
    return total


def sample_balance(snap):
    """(records, records from lost fights) in a training snapshot."""
    n = lost = 0
    for path in glob.glob(f"{snap}/*/*.jsonl.gz"):
        with gzip.open(path, "rt") as f:
            for line in f:
                n += 1
                lost += '"won":0,' in line[:400]
    return n, lost


def start_policy_eval(s, c):
    """Policy-only scorecard of the new candidate next to the champion (same fights): what the live next-action advice
    would be worth. Runs in the background; its REPORT lines go to the log. Not used for adoption."""
    split = c.get("policy_split")
    if not split:
        return
    nets = [f"{s['cand']['name']}={s['cand']['dir']}", f"{s['champion']['name']}={s['champion']['dir']}"]
    out = f"{rdir(s)}/policy"
    shutil.rmtree(out, ignore_errors=True)
    os.makedirs(out, exist_ok=True)
    with open(f"{out}/measure.log", "w") as log:
        subprocess.Popen([PY, f"{ROOT}/tools/rai_loop/measure_policy.py", "--out", out, "--build", c["build"], "--split", split,
                          "--workers", "3", *nets], cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)


def train_combat(s, c):
    R = rdir(s); cand = f"{R}/cand"
    pool = list(dict.fromkeys(list(c["base_data"]) + s["pool"] + round_data(s)))
    files = closed_files(pool)
    shutil.rmtree(f"{R}/snap", ignore_errors=True)
    for f in files:
        dst = f"{R}/snap/{pool.index(os.path.dirname(f))}"
        os.makedirs(dst, exist_ok=True); shutil.copy(f, dst)
    dropped = drop_illegal_fights(f"{R}/snap")
    event("filter", round=s["round"], **dropped)
    logmd(f"r{s['round']} training filter: dropped {dropped['records']} records of {dropped['fights']} fights that used an illegal "
          f"curse skip (Knowledge Demon bug)")
    n0, lost0 = sample_balance(f"{R}/snap")
    skipped = drop_turnskip_records(f"{R}/snap", pool, set(c.get("turnskip_dirs", [])))
    n1, lost1 = sample_balance(f"{R}/snap")
    event("filter_turnskip", round=s["round"], **skipped, lost_before=lost0, lost_after=lost1, snapshot_records=n1)
    logmd(f"r{s['round']} training filter: dropped {skipped['records']} suspect skipped-turn decisions (pre-fix data only); "
          f"records from lost fights {lost0} -> {lost1} of {n1}")
    if lost1 < 0.8 * lost0:  # a filter must not quietly strip the losing examples the value net learns from
        raise RuntimeError(f"filters removed too many lost-fight records ({lost0} -> {lost1}); not training")
    for d in ("feat", "model"):
        shutil.rmtree(f"{cand}/{d}", ignore_errors=True)
    os.makedirs(cand, exist_ok=True)
    log = open(f"{cand}/train.log", "w")
    event("stage_start", round=s["round"], stage="train_combat", files=len(files), pool=pool)
    t0 = time.time()
    r = subprocess.run([DOTNET, c["build"]], cwd=ROOT, stdout=log, stderr=subprocess.STDOUT,
                       env=dict(os.environ, PROBE_MODE="featurize", FEAT_IN=f"{R}/snap", FEAT_OUT=f"{cand}/feat"))
    if r.returncode != 0:
        raise RuntimeError(f"featurize failed, see {cand}/train.log")
    shutil.copy(c["vocab"], f"{cand}/feat/vocab.json")
    r = subprocess.run([PY, "train_imitation.py", f"{cand}/feat", c["vocab"], f"{cand}/model", "--init", cur(s)["pt"],
                        "--epochs", str(c["train_epochs"]), "--lr", str(c["train_lr"]), "--arch", c["combat_arch"], "--hard_w", str(c["train_hard_w"])],
                       cwd=f"{ROOT}/ml", stdout=log, stderr=subprocess.STDOUT)
    if r.returncode != 0:
        raise RuntimeError(f"combat training failed, see {cand}/train.log")
    for which in ("policy", "value"):
        r = subprocess.run([PY, "ml/export_onnx.py", f"{cand}/model/model_{which}.pt", c["vocab"], f"{cand}/feat", f"{cand}/{which}.onnx"],
                           cwd=ROOT, stdout=log, stderr=subprocess.STDOUT)
        if r.returncode != 0:
            raise RuntimeError(f"export failed, see {cand}/train.log")
    ev = json.load(open(f"{cand}/model/eval.json"))
    samples = next((l.split()[1] for l in open(f"{cand}/train.log") if l.startswith("samples ")), "?")
    s["cand"] = {"name": f"auto_r{s['round']}", "dir": cand, "pt": f"{cand}/model/model.pt", "samples": samples,
                 "heldout_acc": round(ev["policy_acc"], 4), "brier": round(ev["brier"], 4)}
    event("stage_done", round=s["round"], stage="train_combat", minutes=round((time.time() - t0) / 60, 1), **s["cand"])
    logmd(f"r{s['round']} combat candidate {s['cand']['name']}: {samples} samples from {len(files)} files; held-out oracle acc "
          f"{ev['policy_acc']:.3f}, brier {ev['brier']:.4f}")


def train_run(s, c):
    R = rdir(s); out = f"{R}/run_cand"
    n = teach_labels()
    new = n - s.get("run_labels_used", 0)
    if new < c["run_min_new_labels"]:
        s["run_cand"] = None
        event("run_train_skip", round=s["round"], labels=n, new=new)
        logmd(f"r{s['round']} run candidate skipped: {new} new teacher labels (< {c['run_min_new_labels']}), total {n}")
        return
    dirs = sorted(glob.glob(f"{U}/data/runteach/gen*"))
    t0 = time.time()
    r = subprocess.run([PY, f"{ROOT}/tools/rai_loop/run_train.py", "--teach", ",".join(dirs), "--human_train", c["run_human_train"],
                        "--human_test", c["run_human_test"], "--vocab", c["run_vocab"], "--init", s["run_champion"]["pt"], "--out_dir", out,
                        "--teach_w", str(c["run_teach_w"]), "--epochs", str(c["run_epochs"]), "--lr", str(c["run_lr"])],
                       cwd=ROOT, capture_output=True, text=True)
    if r.returncode != 0:
        raise RuntimeError(f"run training failed: {(r.stdout + r.stderr)[-500:]}")
    rep = json.loads(r.stdout.strip().splitlines()[-1])
    s["run_cand"] = {"name": f"run_r{s['round']}", "pt": f"{out}/run.pt", "onnx": f"{out}/run.onnx", "labels": n}
    s["run_labels_used_pending"] = n
    event("stage_done", round=s["round"], stage="train_run", minutes=round((time.time() - t0) / 60, 1), **rep)
    tb, ta = rep.get("teacher_test_before", {}).get("all", {}), rep.get("teacher_test_after", {}).get("all", {})
    logmd(f"r{s['round']} run candidate run_r{s['round']}: {rep['teacher_train']} teacher labels ({rep['changed_labels']} differ from the policy's pick) "
          f"+ human data; human held-out agreement {rep['human_test_before']['acc']:.3f} -> {rep['human_test_after']['acc']:.3f}"
          + (f"; teacher held-out {tb.get('acc')} -> {ta.get('acc')} (n {ta.get('n')})" if ta else ""))


def start_probe(s, c, model, tag):
    """Quick reference probe (user request): one boss fight the champion lost at the human's HP, played by `model`
    (first try + retries) in the background; logged when done. Not used for any decision."""
    pr = c.get("probe")
    if not pr:
        return
    d = f"{AUTO}/probe/{tag}"
    shutil.rmtree(d, ignore_errors=True)
    j = job_new(f"probe_{tag}", d, {"PROBE_MODE": "gauntlet", "BOTS": c["bot"], "PROBE_HISTORY": pr["history"], "PROBE_BUILD": "all",
                                    **c.get("eval_gauntlet_env", {}), "GAUNTLET_ONLY_FLOOR": pr["floor"], **net_env(model["dir"])},
                1, "gauntlet", build=pr["build"])
    s.setdefault("probes", []).append({"job": j, "model": model["name"], "tag": tag})
    logmd(f"probe started: {model['name']} on {pr['desc']}")


def finish_probes(s, c):
    pr = c.get("probe") or {}
    for p in list(s.get("probes", [])):
        j = p["job"]
        schedule([j], c, c["cores"] + 1)  # one extra slot: a single short fight
        if not job_done(j):
            continue
        s["probes"].remove(p)
        f = next((f for f in gauntlet_results(j["dir"])[1] if f["Floor"] == int(pr.get("floor", -1))), None)
        retries = [json.loads(l[7:]) for g in glob.glob(f"{j['dir']}/*.out") for l in open(g, errors="replace") if l.startswith("GRETRY ")]
        if f is None:
            logmd(f"PROBE {p['model']}: no result (see {j['dir']})")
            continue
        first = f.get("firstWon", f["won"])
        msg = (f"PROBE {p['model']} on {pr.get('desc')}: first try {'WON' if first else 'lost'}"
               + (f" with {f['enter'] - f['botLost']} HP left (lost {f['botLost']}, human lost {f['humanLost']})" if first else "")
               + "".join(f"; retry {r['bot']} {'WON hp ' + str(r['hp']) if r['won'] else 'lost'}" for r in retries))
        event("probe", model=p["model"], first=first, won=f["won"], lost=f["botLost"], human_lost=f["humanLost"], retries=retries)
        logmd(msg)


def eval_round(s, c):
    return s["round"] % max(1, c.get("eval_every", 1)) == 0


def stage_train(s, c):
    train_combat(s, c)
    start_probe(s, c, s["cand"], f"r{s['round']}")
    start_policy_eval(s, c)
    if c["run_teach_workers"] > 0 and eval_round(s, c):
        train_run(s, c)
    else:
        s["run_cand"] = None
    if not eval_round(s, c):
        # between evaluation rounds every candidate is adopted as the base of the next round (no evaluation)
        s["latest"] = {k: s["cand"][k] for k in ("name", "dir", "pt")}
        event("adopt_unevaluated", round=s["round"], model=s["cand"]["name"])
        logmd(f"r{s['round']} {s['cand']['name']} becomes the base of the next round without evaluation "
              f"(next evaluation at round {(s['round'] // c['eval_every'] + 1) * c['eval_every']})")
        s["skip_to_next_round"] = True
    return True


def stage_eval(s, c):
    R = rdir(s); champ = s["champion"]
    if "eval" not in s["jobs"]:
        budget = c["cores"] - c["run_teach_workers"]
        adopt_env = c.get("adopt_env", {})
        jobs = [gauntlet_job("cand_dev", f"{R}/cand_dev", s["cand"]["dir"], c["adopt_split"], c, budget, adopt_env)]
        if champ.get("dev_build") != c["build"] or not champ.get("dev_dir") or champ.get("dev_split", c["adopt_split"]) != c["adopt_split"]:
            jobs[0]["max"] = budget // 2
            jobs.append(gauntlet_job("champ_dev", f"{R}/champ_dev", champ["dir"], c["adopt_split"], c, budget - budget // 2, adopt_env))
        if s.get("run_cand"):
            jobs += a10_jobs("a10_runcand", f"{R}/a10_runcand", s, c, s["run_cand"])
            key = a10_key(s, c)
            if key not in s["a10_cache"]:
                jobs += a10_jobs("a10_runchamp", f"{R}/a10_runchamp", s, c, s["run_champion"])
        s["jobs"]["eval"] = jobs
        names = sorted({j["name"].rsplit("_", 1)[0] if j["single"] else j["name"] for j in jobs})
        event("stage_start", round=s["round"], stage="eval", jobs=names)
        logmd(f"r{s['round']} eval started: " + ", ".join(names))
    jobs = s["jobs"]["eval"]
    for j in jobs:
        if j["kind"] == "gauntlet" and not j["stopped"] and count_lines(j["dir"], "GAUNTLET ") >= c["eval_max_runs"]:
            job_stop(j)
            logmd(f"r{s['round']} {j['name']} reached {c['eval_max_runs']} runs: queue closed, waiting for the runs in progress")
    schedule(jobs, c, stage_budget(c, s))
    progress(s, [j for j in jobs if j["kind"] == "gauntlet"], min(c["eval_max_runs"], nruns(c["adopt_split"])))
    check_failed(jobs)
    if all(job_done(j) for j in jobs):
        g = {j["name"]: j for j in jobs}
        if "champ_dev" in g:
            champ["dev_dir"], champ["dev_build"], champ["dev_split"] = g["champ_dev"]["dir"], c["build"], c["adopt_split"]
            if champ.get("dev_dir_old"):
                det = gauntlet_compare(g["champ_dev"]["dir"], champ["dev_dir_old"])
                event("determinism_check", round=s["round"], **det)
                logmd(f"r{s['round']} champion {champ['name']} re-measured on dev: cleared {det['cand']['cleared']} vs earlier "
                      f"{det['champ']['cleared']}, fights won {det['fights_won']} (equal = deterministic)")
        if any(j["name"].startswith("a10_runchamp") for j in jobs):
            s["a10_cache"][a10_key(s, c)] = f"{R}/a10_runchamp"
        return True
    return False


def progress(s, jobs, total):
    for j in jobs:
        n = count_lines(j["dir"], "GAUNTLET ")
        marks = j.setdefault("marks", [])
        for pct in (33, 66):
            if pct not in marks and n >= total * pct / 100:
                marks.append(pct)
                msg = f"r{s['round']} {j['name']} {pct}%: {n}/{total} runs"
                if j["name"] == "cand_dev" and s["champion"].get("dev_dir"):
                    part = gauntlet_compare(j["dir"], s["champion"]["dev_dir"])
                    msg += f"; so far cleared {part['cand']['cleared']}/{part['cand']['human_won']} vs champion {part['champ']['cleared']} on the same {part['paired_runs']} runs"
                logmd(msg); event("progress", round=s["round"], job=j["name"], done=n, total=total)


def stage_decide(s, c):
    champ = s["champion"]; R = rdir(s)
    if not champ.get("dev_dir"):
        return False  # baseline still running
    cmp_ = gauntlet_compare(f"{R}/cand_dev", champ["dev_dir"])
    dc, db = cmp_["cand"]["cleared"], cmp_["champ"]["cleared"]
    if c["adopt_rule"] == "fights":  # elite/boss exam: lost fights must not increase
        adopt = cmp_["fights_won"][0] >= cmp_["fights_won"][1]
        if abs(cmp_["fights_won"][0] - cmp_["fights_won"][1]) <= 3:
            logmd(f"r{s['round']} note: fights won differ by 3 or less ({cmp_['fights_won'][0]} vs {cmp_['fights_won'][1]} of "
                  f"{cmp_['paired_fights']}): difference not clear")
    elif c["adopt_rule"] == "not_worse":
        adopt = dc >= db and cmp_["fights_won"][0] >= cmp_["fights_won"][1]
    else:
        adopt = dc >= db + c["adopt_min_clear_gain"] or (dc == db and cmp_["fights_won"][0] > cmp_["fights_won"][1])
    s["decision"] = {"adopt": adopt, **cmp_}
    event("decision", round=s["round"], what="combat", adopt=adopt, **cmp_)
    logmd(f"r{s['round']} COMBAT decision on dev ({cmp_['paired_runs']} paired runs): {s['cand']['name']} cleared {dc}/{cmp_['cand']['human_won']} "
          f"vs champion {champ['name']} {db}; fights won {cmp_['fights_won'][0]} vs {cmp_['fights_won'][1]}; HP lost (both won) "
          f"{cmp_['hp_lost_both_won'][0]} vs {cmp_['hp_lost_both_won'][1]} -> {'ADOPT' if adopt else 'keep champion'}")
    s["run_decision"] = None
    if s.get("run_cand"):
        rc = a10_compare(f"{R}/a10_runcand", s["a10_cache"][a10_key(s, c)])
        wc, wb = rc["cand"]["wins"], rc["champ"]["wins"]
        radopt = wc > wb or (wc == wb and rc["floor_gain"] >= c["run_min_floor_gain"])
        s["run_decision"] = {"adopt": radopt, **rc}
        event("decision", round=s["round"], what="run", adopt=radopt, **rc)
        logmd(f"r{s['round']} RUN decision on A10 ({rc['paired']} paired seeds, combat {champ['name']}): {s['run_cand']['name']} wins {wc} vs "
              f"champion {s['run_champion']['name']} {wb}; avg floor {rc['cand']['avg_floor']} vs {rc['champ']['avg_floor']} "
              f"(gain {rc['floor_gain']} +- {rc['floor_gain_se']}, better {rc['better_runs']} / worse {rc['worse_runs']} seeds); act2 "
              f"{rc['cand']['act2']:.0%} vs {rc['champ']['act2']:.0%}, act3 {rc['cand']['act3']:.0%} vs {rc['champ']['act3']:.0%} -> "
              f"{'ADOPT' if radopt else 'keep champion'}")
        s["run_labels_used"] = s.pop("run_labels_used_pending", s.get("run_labels_used", 0))
        if radopt:
            s["a10_cache"][a10_key(s, c, s["run_cand"])] = f"{R}/a10_runcand"
            s["run_history"].append({"name": s["run_champion"]["name"], "until_round": s["round"]})
            s["run_champion"] = {**s["run_cand"], "since_round": s["round"]}
    if not adopt and s.get("latest"):
        logmd(f"r{s['round']} rollback: the next rounds build on {champ['name']} again (unevaluated {s['latest']['name']} and its descendants dropped)")
    s.pop("latest", None)
    if adopt:
        s["history"].append({"name": champ["name"], "until_round": s["round"]})
        s["champion"] = {"name": s["cand"]["name"], "dir": s["cand"]["dir"], "pt": s["cand"]["pt"],
                         "dev_dir": f"{R}/cand_dev", "dev_build": c["build"], "dev_split": c["adopt_split"], "since_round": s["round"]}
    return True


def stage_report(s, c):
    """Start the report runs and move on at once: they finish in the background (finish_reports) while the next round
    collects."""
    R = rdir(s)
    jobs = []
    test = bool(s["decision"]["adopt"]) and c.get("test_reports", True)
    if test:
        jobs.append(gauntlet_job("champ_test", f"{R}/champ_test", s["champion"]["dir"], c["test_split"], c, c["test_workers"]))
    key = a10_key(s, c)
    if c.get("a10_reports", True) and key not in s["a10_cache"] and key not in [r["key"] for r in s["pending_reports"]]:
        jobs += a10_jobs("a10_pair", f"{R}/a10_pair", s, c, s["run_champion"])
    if jobs:
        s["pending_reports"].append({"round": s["round"], "jobs": jobs, "key": key, "combat": s["champion"]["name"], "run": s["run_champion"]["name"],
                                     "test": test, "test_ref": s["test_ref"], "dir": R})
        if test:
            s["test_ref"] = f"{R}/champ_test"
        event("stage_start", round=s["round"], stage="report_background")
        logmd(f"r{s['round']} report runs started in the background: " + (f"combat {s['champion']['name']} on test_eval; " if test else "")
              + (f"A10 pair (run {s['run_champion']['name']}, combat {s['champion']['name']})" if any(j['name'].startswith('a10') for j in jobs) else ""))
    return True


def finish_reports(s, c):
    for rep in list(s["pending_reports"]):
        jobs = rep["jobs"]
        schedule(jobs, c)
        if not all(job_done(j) for j in jobs):
            continue
        s["pending_reports"].remove(rep)
        msg = []
        if rep["test"]:
            tr = gauntlet_compare(f"{rep['dir']}/champ_test", rep["test_ref"])
            event("report", round=rep["round"], what="test_eval", champion=rep["combat"], **tr)
            msg.append(f"combat {rep['combat']} test_eval: cleared {tr['cand']['cleared']}/{tr['cand']['human_won']} (previous "
                       f"{tr['champ']['cleared']} on the same {tr['paired_runs']} runs), survived {tr['cand']['survived']}/{tr['cand']['fights']}, "
                       f"HP lost/won fight {tr['cand']['hp_lost_per_won']}")
        if any(j["name"].startswith("a10_pair") for j in jobs):
            s["a10_cache"][rep["key"]] = f"{rep['dir']}/a10_pair"
            a = a10_summary(a10_runs(f"{rep['dir']}/a10_pair"))
            event("report", round=rep["round"], what="a10", run=rep["run"], combat=rep["combat"], **a)
            msg.append(f"A10 {a['runs']} seeds (run {rep['run']}, combat {rep['combat']}): wins {a['wins']}, avg floor "
                       f"{a['avg_floor']}, act2 {a['act2']:.0%}, act3 {a['act3']:.0%}, combat win {a['combat_win']:.1%}")
        logmd(f"r{rep['round']} REPORT " + "; ".join(msg))


def _old_stage_report(s, c):
    R = rdir(s)
    if "report" not in s["jobs"]:
        jobs = []
        if s["decision"]["adopt"]:
            jobs.append(gauntlet_job("champ_test", f"{R}/champ_test", s["champion"]["dir"], c["test_split"], c, c["test_workers"]))
        if a10_key(s, c) not in s["a10_cache"]:
            jobs += a10_jobs("a10_pair", f"{R}/a10_pair", s, c, s["run_champion"])
        s["jobs"]["report"] = jobs
        if not jobs:
            return True
        event("stage_start", round=s["round"], stage="report")
        logmd(f"r{s['round']} report runs started: " + (f"combat {s['champion']['name']} on test_eval; " if s["decision"]["adopt"] else "")
              + f"A10 pair (run {s['run_champion']['name']}, combat {s['champion']['name']})")
    jobs = s["jobs"]["report"]
    schedule(jobs, c, stage_budget(c, s))
    check_failed(jobs)
    if all(job_done(j) for j in jobs):
        msg = []
        if s["decision"]["adopt"]:
            tr = gauntlet_compare(f"{R}/champ_test", s["test_ref"])
            s["champion"]["test"] = tr["cand"]
            event("report", round=s["round"], what="test_eval", champion=s["champion"]["name"], **tr)
            msg.append(f"combat {s['champion']['name']} test_eval: cleared {tr['cand']['cleared']}/{tr['cand']['human_won']} (previous "
                       f"{tr['champ']['cleared']} on the same {tr['paired_runs']} runs), survived {tr['cand']['survived']}/{tr['cand']['fights']}, "
                       f"HP lost/won fight {tr['cand']['hp_lost_per_won']}")
            s["test_ref"] = f"{R}/champ_test"
        if any(j["name"].startswith("a10_pair") for j in jobs):
            s["a10_cache"][a10_key(s, c)] = f"{R}/a10_pair"
        a = a10_summary(a10_runs(s["a10_cache"][a10_key(s, c)]))
        event("report", round=s["round"], what="a10", run=s["run_champion"]["name"], combat=s["champion"]["name"], **a)
        msg.append(f"A10 {a['runs']} seeds (run {s['run_champion']['name']}, combat {s['champion']['name']}): wins {a['wins']}, avg floor "
                   f"{a['avg_floor']}, act2 {a['act2']:.0%}, act3 {a['act3']:.0%}, combat win {a['combat_win']:.1%}")
        logmd(f"r{s['round']} REPORT " + "; ".join(msg))
        return True
    return False


STAGES = ["baseline", "collect", "train", "eval", "decide", "report"]


def next_round(s):
    R = rdir(s)
    s["pool"] += [d for d in round_data(s) if d not in s["pool"]]
    json.dump({k: s.get(k) for k in ("round", "champion", "cand", "decision", "run_champion", "run_cand", "run_decision")},
              open(f"{R}/summary.json", "w"), indent=1)
    event("round_done", round=s["round"], champion=s["champion"]["name"], run_champion=s["run_champion"]["name"])
    s["round"] += 1; s["stage"] = "collect"; s["jobs"] = {}; s.pop("attach", None)
    for k in ("cand", "decision", "stop_time", "stragglers", "run_cand", "run_decision", "collect_deadline", "collect_wmin", "collect_tick"):
        s.pop(k, None)


# ---------------------------------------------------------------- status
def write_status(s, c):
    lines = ["# 작업 상태 (자동 루프 tools/rai_loop/loop.py가 유지)", "", f"갱신: {now()}", "",
             f"- 라운드 r{s['round']}, 단계 **{s['stage']}**{' (일시정지)' if c['pause'] else ''}{' (막힘: ' + s['blocked'] + ')' if s.get('blocked') else ''}",
             f"- 전투 챔피언: {s['champion']['name']} ({s['champion']['dir']})",
             f"- 런 챔피언: {s['run_champion']['name']} ({s['run_champion']['onnx']})",
             f"- 런 교사 라벨 누적: {teach_labels()} (세대 {s.get('teach_gen', 0)})",
             f"- 코어 사용: {probe_procs()}/{c['cores']}", "", "| 작업 | 워커(살아있음/최대) | 결과 수 | 출력 |", "|---|---|---|---|"]
    groups = list(s["jobs"].values()) + ([s["bg_baseline"]] if s.get("bg_baseline") else []) + [[p["job"]] for p in s.get("probes", [])] + [r["jobs"] for r in s.get("pending_reports", [])] + ([s["teach"]["jobs"]] if s.get("teach") else [])
    for js in groups:
        agg = {}
        for j in js:
            key = j["name"].rsplit("_", 1)[0] if j["single"] else j["name"]
            a = agg.setdefault(key, [0, 0, 0, os.path.dirname(j["dir"]) if j["single"] else j["dir"]])
            a[0] += len(job_alive(j)); a[1] += j["max"]; a[2] += count_lines(j["dir"], PREFIX[j["kind"]])
        for k, (al, mx, n, d) in agg.items():
            lines.append(f"| {k} | {al}/{mx} | {n} | {d} |")
    lines += ["", f"이벤트: {AUTO}/events.jsonl, 사람용 기록: {U}/loop/log.md ([auto] 줄), 설정: {AUTO}/config.json"]
    open(f"{U}/loop/status.md", "w").write("\n".join(lines) + "\n")


# ---------------------------------------------------------------- main
def upgrade_state(s):
    s.setdefault("run_champion", {"name": "run_v4_bc", "pt": f"{U}/models/run_v4_bc.pt", "onnx": f"{U}/models/run_v4_bc.onnx"})
    s.setdefault("run_history", []); s.setdefault("a10_cache", {}); s.setdefault("teach_gen", 0); s.setdefault("pending_reports", [])
    if s.get("stage") == "eval_dev":
        s["stage"] = "eval"
    for js in list(s.get("jobs", {}).values()) + ([s["teach"]["jobs"]] if s.get("teach") else []):
        for j in js:
            for k, v in (("build", None), ("single", False), ("stopfile", None)):
                j.setdefault(k, v)
    return s


def main():
    os.makedirs(AUTO, exist_ok=True)
    open(f"{AUTO}/daemon.pid", "w").write(str(os.getpid()))
    signal.signal(signal.SIGTERM, lambda *_: (event("daemon_exit", reason="SIGTERM"), sys.exit(0)))
    s = load_state()
    if s is None:
        raise SystemExit(f"no {AUTO}/state.json; create it with tools/rai_loop/init_state.py")
    s = upgrade_state(s); save_state(s)
    event("daemon_start", round=s["round"], stage=s["stage"])
    last_status = 0
    while True:
        c = cfg(); reap()
        if not c["pause"] and not s.get("blocked"):
            try:
                finish_baseline(s, c)
                finish_probes(s, c)
                finish_reports(s, c)  # short report runs first, the stage fills the remaining cores
                st = s["stage"]
                fn = {"baseline": stage_baseline, "collect": stage_attach if s.get("attach") else stage_collect, "train": stage_train, "eval": stage_eval,
                      "decide": stage_decide, "report": stage_report}[st]
                held = st == "collect" and "collect" not in s["jobs"] and s["round"] >= c.get("hold_before_round", 10 ** 9)
                if held and s.get("held_round") != s["round"]:
                    s["held_round"] = s["round"]
                    logmd(f"holding before r{s['round']} collect (config hold_before_round); remove the key to continue")
                done = False if held else fn(s, c)
                if done and s.pop("skip_to_next_round", False):
                    next_round(s)
                elif done:
                    i = STAGES.index(st)
                    if i + 1 < len(STAGES):
                        s["stage"] = STAGES[i + 1]
                    else:
                        next_round(s)
                background(s, c)
                save_state(s)
                if done:
                    continue
            except Exception as e:  # stop starting new work; running workers continue; a human fixes and clears "blocked"
                s["blocked"] = f"{type(e).__name__}: {e}"[:500]
                event("blocked", round=s["round"], stage=s["stage"], error=s["blocked"])
                logmd(f"r{s['round']} BLOCKED at {s['stage']}: {s['blocked']}")
                save_state(s)
        else:
            s2 = load_state()
            if s2 is not None:
                s = upgrade_state(s2)
        if time.time() - last_status > 60:
            write_status(s, c); last_status = time.time()
        time.sleep(20)


if __name__ == "__main__":
    main()
