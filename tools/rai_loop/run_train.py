#!/usr/bin/env python3
"""Run-policy learning step of the loop: human choice imitation data + same-seed teacher labels -> candidate run net.

Teacher records (PROBE_MODE=runteach, *.jsonl, plain text, maybe a partial last line) carry the run-net record format
plus kind / a (best candidate) / default / scores / margin. Runs are split 90/10 by run id hash into train/held-out.
Training = ml/choice_bc.py from the champion run net on human train (w=1) + teacher train (w=teach_w); the best epoch is
picked on teacher held-out agreement when there are >= 200 held-out labels, else on human held-out agreement.
usage: run_train.py --teach DIR[,DIR] --human_train F --human_test F --vocab V --init PT --out_dir D [--teach_w 3] [--epochs 4]
prints one JSON line with the result; writes D/run.pt, D/run.onnx, D/report.json
"""
import argparse, glob, gzip, hashlib, json, os, subprocess, sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
PY = f"{ROOT}/.venv/bin/python"


def read_teacher(dirs):
    recs = []
    for d in dirs:
        for f in sorted(glob.glob(f"{d}/*.jsonl")):
            for line in open(f, errors="replace"):
                try:
                    recs.append(json.loads(line))
                except json.JSONDecodeError:
                    pass  # partial last line of a file still being written
    return recs


def held(run):
    return int(hashlib.md5(run.encode()).hexdigest(), 16) % 10 == 0


def agreement(pt, vocab, path):
    """Per-kind agreement of a run net with the labels in a jsonl.gz file (uses choice_bc.evaluate)."""
    code = f"""
import json, sys, torch
sys.path.insert(0, {repr(ROOT + '/ml')})
from run_ppo import load, make_run_net
from choice_bc import evaluate, kinds_of
net = make_run_net(json.load(open({vocab!r})), torch.load({pt!r}, map_location='cpu'))
print(json.dumps(evaluate(net, load([{path!r}]), kinds_of({path!r}), 'cpu')))
"""
    r = subprocess.run([PY, "-c", code], capture_output=True, text=True, cwd=f"{ROOT}/ml")
    if r.returncode != 0:
        raise RuntimeError(r.stderr[-800:])
    return json.loads(r.stdout.strip().splitlines()[-1])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--teach", required=True); ap.add_argument("--human_train", required=True); ap.add_argument("--human_test", required=True)
    ap.add_argument("--vocab", required=True); ap.add_argument("--init", required=True); ap.add_argument("--out_dir", required=True)
    ap.add_argument("--teach_w", type=float, default=3.0); ap.add_argument("--epochs", type=int, default=4); ap.add_argument("--lr", type=float, default=1e-4)
    a = ap.parse_args()
    for k in ("human_train", "human_test", "vocab", "init", "out_dir"):
        setattr(a, k, os.path.abspath(getattr(a, k)))
    a.teach = ",".join(os.path.abspath(d) for d in a.teach.split(",") if d)
    os.makedirs(a.out_dir, exist_ok=True)
    recs = read_teacher([d for d in a.teach.split(",") if d])
    tr = [r for r in recs if not held(r["run"])]; te = [r for r in recs if held(r["run"])]
    merged, tfile = f"{a.out_dir}/train.jsonl.gz", f"{a.out_dir}/teach_test.jsonl.gz"
    with gzip.open(merged, "wt") as out:
        for line in gzip.open(a.human_train, "rt"):
            out.write(line)
        for r in tr:
            r["w"] = a.teach_w
            out.write(json.dumps(r) + "\n")
    with gzip.open(tfile, "wt") as out:
        for r in te:
            out.write(json.dumps(r) + "\n")
    select = tfile if len(te) >= 200 else a.human_test
    log = open(f"{a.out_dir}/train.log", "w")
    r = subprocess.run([PY, "choice_bc.py", "--train", merged, "--test", select, "--vocab", a.vocab, "--init", a.init,
                        "--out", f"{a.out_dir}/run.pt", "--epochs", str(a.epochs), "--lr", str(a.lr)],
                       cwd=f"{ROOT}/ml", stdout=log, stderr=subprocess.STDOUT)
    if r.returncode != 0:
        raise SystemExit(f"choice_bc failed, see {a.out_dir}/train.log")
    r = subprocess.run([PY, "run_ppo.py", "export", "--vocab", a.vocab, "--init", f"{a.out_dir}/run.pt", "--out", f"{a.out_dir}/run.onnx"],
                       cwd=f"{ROOT}/ml", stdout=log, stderr=subprocess.STDOUT)
    if r.returncode != 0:
        raise SystemExit(f"export failed, see {a.out_dir}/train.log")
    rep = {"teacher_labels": len(recs), "teacher_train": len(tr), "teacher_test": len(te),
           "changed_labels": sum(r["a"] != r["default"] for r in recs), "selected_on": "teacher" if select == tfile else "human",
           "human_test_before": agreement(a.init, a.vocab, a.human_test)["all"], "human_test_after": agreement(f"{a.out_dir}/run.pt", a.vocab, a.human_test)["all"]}
    if te:
        rep["teacher_test_before"] = agreement(a.init, a.vocab, tfile)
        rep["teacher_test_after"] = agreement(f"{a.out_dir}/run.pt", a.vocab, tfile)
    json.dump(rep, open(f"{a.out_dir}/report.json", "w"), indent=1)
    print(json.dumps(rep))


if __name__ == "__main__":
    main()
