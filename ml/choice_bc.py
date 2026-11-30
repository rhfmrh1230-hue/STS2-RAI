"""Behaviour-clone human out-of-combat choices (card rewards, map path, rest site, ancients) into the run net.

Data: PROBE_MODE=humanpicks HP_KINDS=card,rest,ancient,map (records carry "kind"); train/test are separate files
(split by run in tools/make_splits.py). Reports held-out agreement per decision kind, before and after.
usage: python ml/choice_bc.py --train TRAIN.jsonl.gz --test TEST.jsonl.gz --vocab VOCAB --init RUN_PT --out RUN_PT [--epochs N]
"""
import argparse, gzip, json
import numpy as np, torch, torch.nn.functional as F
from run_ppo import RunNet, load, batch, load_grown, make_run_net


def kinds_of(path):
    return np.array([json.loads(l).get("kind", "card") for l in gzip.open(path, "rt")])


def w_of(path):
    """Per-record loss weight (field "w", default 1): e.g. same-seed teacher labels mixed into human data."""
    return np.array([json.loads(l).get("w", 1.0) for l in gzip.open(path, "rt")], np.float32)


def asc_of(path):
    return np.array([json.loads(l).get("asc", 0) for l in gzip.open(path, "rt")])


def evaluate(net, d, kinds, dev):
    net.eval(); out = {}
    preds = []
    with torch.no_grad():
        for i in range(0, len(d["a"]), 4096):
            idx = np.arange(i, min(len(d["a"]), i + 4096))
            logits, _ = net(*batch(d, idx, dev)); preds.append(logits.argmax(-1).cpu().numpy())
    pred = np.concatenate(preds); a = d["a"]; nc = d["cand_mask"].sum(1).astype(int)
    for k in sorted(set(kinds)) + ["all"]:
        m = kinds == k if k != "all" else np.ones(len(a), bool)
        if not m.any(): continue
        r = {"n": int(m.sum()), "acc": round(float((pred[m] == a[m]).mean()), 3),
             "chance": round(float((1.0 / np.maximum(1, nc[m])).mean()), 3)}
        if k == "card": r.update(pred_skip=round(float((pred[m] == nc[m] - 1).mean()), 3), human_skip=round(float((a[m] == nc[m] - 1).mean()), 3))
        out[k] = r
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--train", required=True); ap.add_argument("--test", required=True); ap.add_argument("--vocab", required=True)
    ap.add_argument("--init", default=None); ap.add_argument("--arch", default=None, help="tf = transformer (when no --init)"); ap.add_argument("--out", required=True)
    ap.add_argument("--hi_w", type=float, default=1.0, help="loss weight of decisions from ascension >= 8 runs")
    ap.add_argument("--epochs", type=int, default=12); ap.add_argument("--lr", type=float, default=3e-4); ap.add_argument("--bs", type=int, default=256)
    a = ap.parse_args()
    dev = "cuda" if torch.cuda.is_available() else "cpu"
    net = make_run_net(json.load(open(a.vocab)), torch.load(a.init, map_location="cpu") if a.init else None, a.arch).to(dev)
    tr, te = load([a.train]), load([a.test])
    ktr, kte = kinds_of(a.train), kinds_of(a.test)
    wtr = np.where(asc_of(a.train) >= 8, a.hi_w, 1.0).astype(np.float32) * w_of(a.train)
    hi_te = asc_of(a.test) >= 8
    print(json.dumps({"train": len(tr["a"]), "test": len(te["a"]), "before": evaluate(net, te, kte, dev)}), flush=True)
    opt = torch.optim.AdamW(net.parameters(), lr=a.lr, weight_decay=0.05)
    rng = np.random.default_rng(0); best, best_state = -1.0, None
    for ep in range(a.epochs):
        net.train(); perm = rng.permutation(len(tr["a"]))
        for i in range(0, len(perm), a.bs):
            idx = np.sort(perm[i:i + a.bs])
            logits, _ = net(*batch(tr, idx, dev))
            wt = torch.from_numpy(wtr[idx]).to(dev)
            loss = (F.cross_entropy(logits, torch.from_numpy(tr["a"][idx]).to(dev), reduction="none") * wt).sum() / wt.sum()
            opt.zero_grad(set_to_none=True); loss.backward(); torch.nn.utils.clip_grad_norm_(net.parameters(), 0.5); opt.step()
        ev = evaluate(net, te, kte, dev)
        ev["all_A8+"] = evaluate(net, {k: v[hi_te] for k, v in te.items() if hasattr(v, "__len__") and len(v) == len(hi_te)}, kte[hi_te], dev)["all"] if hi_te.any() else None
        print(json.dumps({"epoch": ep + 1, **ev}), flush=True)
        if ev["all"]["acc"] > best: best, best_state = ev["all"]["acc"], {k: v.detach().clone() for k, v in net.state_dict().items()}
    net.load_state_dict(best_state); torch.save(net.state_dict(), a.out)
    print(json.dumps({"best_all_acc": best, "final": evaluate(net, te, kte, dev)}))


if __name__ == "__main__":
    main()
