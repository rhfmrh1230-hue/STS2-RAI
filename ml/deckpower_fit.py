"""Fit P(bot wins a hard fight | deck power, HP, act, room) from benchmarked history fights.

Inputs: DP lines (PROBE_MODE=deckpower PROBE_HARD=1 output) and bots-benchmark JSONL results for the same scenarios.
usage: python ml/deckpower_fit.py --dp '_userdata/eval/dphard/*.out' --bench a.jsonl,b.jsonl --out model.json
Writes standardization + logistic weights (JSON) used by ml/reward_teacher.py.
"""
import argparse, glob, json, re
import numpy as np
import torch

NAMES = ["dmgE", "dmgL", "blkE", "blkL", "hp", "hpfrac", "deck", "act", "boss"]


def features(dmg, blk, deck, hp, max_hp, act, boss):
    return [np.mean(dmg[:3]), np.mean(dmg[5:]), np.mean(blk[:3]), np.mean(blk[5:]), hp / 50, hp / max(1, max_hp), deck / 20, act, float(boss)]


def fit(X, y, l2=1e-2, steps=2000):
    Xt, yt = torch.tensor(X, dtype=torch.float32), torch.tensor(y, dtype=torch.float32)
    w = torch.zeros(X.shape[1], requires_grad=True); b = torch.zeros(1, requires_grad=True)
    opt = torch.optim.LBFGS([w, b], max_iter=steps)
    def closure():
        opt.zero_grad()
        loss = torch.nn.functional.binary_cross_entropy_with_logits(Xt @ w + b, yt) + l2 * (w ** 2).sum()
        loss.backward(); return loss
    opt.step(closure)
    return w.detach().numpy(), float(b.item())


def auc(p, y):
    o = np.argsort(p); r = np.empty(len(p)); r[o] = np.arange(len(p))
    pos = y == 1
    return (r[pos].mean() - (pos.sum() - 1) / 2) / (~pos).sum()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dp", required=True); ap.add_argument("--bench", required=True); ap.add_argument("--out", required=True)
    a = ap.parse_args()
    dp = {}
    for p in glob.glob(a.dp):
        for l in open(p):
            m = re.match(r"DP (\S+) deck (\d+):.*dmg \[([\d ]+)\] blk \[([\d ]+)\]", l)
            if m: dp[m[1]] = (int(m[2]), [float(x) for x in m[3].split()], [float(x) for x in m[4].split()])
    X, y, grp = [], [], []
    for f in a.bench.split(","):
        for l in open(f):
            r = json.loads(l)
            if r["scenario"] not in dp or "4x2" not in r["bot"]: continue  # rollout-family bots only
            deck, d, b = dp[r["scenario"]]
            X.append(features(d, b, deck, r["startHp"], r["maxHp"], r["act"], r["room"] == "Boss")); y.append(1.0 if r["won"] else 0.0)
            grp.append(hash(r["scenario"].split("@")[0]) % 5)
    X, y, grp = np.array(X), np.array(y), np.array(grp)
    mu, sd = X.mean(0), X.std(0) + 1e-6
    Z = (X - mu) / sd
    print(f"samples {len(y)} fights {len(dp)} win rate {y.mean():.3f}")
    for cols, label in [([4, 5, 7, 8], "hp/act/room only"), (list(range(len(NAMES))), "with deck power")]:
        ps = np.zeros(len(y))
        for k in range(5):  # cross-validate by run
            tr, te = grp != k, grp == k
            w, b = fit(Z[tr][:, cols], y[tr]); ps[te] = 1 / (1 + np.exp(-(Z[te][:, cols] @ w + b)))
        print(f"  {label:18} run-grouped CV AUC {auc(ps, y):.3f}")
    w, b = fit(Z, y)
    print("  standardized coefficients:", {n: round(float(v), 2) for n, v in zip(NAMES, w)})
    json.dump({"names": NAMES, "mu": mu.tolist(), "sd": sd.tolist(), "w": w.tolist(), "b": b}, open(a.out, "w"), indent=1)


if __name__ == "__main__":
    main()
