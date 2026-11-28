"""Behaviour-clone the human's card-reward picks into the run net (warm start), with a held-out run split.

usage: python ml/human_bc.py --data FILE.jsonl.gz --vocab VOCAB --init RUN_PT --out RUN_PT [--epochs N]
Reports held-out pick agreement (top-1) before/after, and the skip rate the model predicts vs the human's.
"""
import argparse, json, zlib
import numpy as np, torch, torch.nn.functional as F
from run_ppo import RunNet, load, batch, load_grown

ap = argparse.ArgumentParser()
ap.add_argument("--data", required=True); ap.add_argument("--vocab", required=True)
ap.add_argument("--init", required=True); ap.add_argument("--out", required=True)
ap.add_argument("--epochs", type=int, default=30); ap.add_argument("--lr", type=float, default=1e-4)
args = ap.parse_args()
dev = "cuda" if torch.cuda.is_available() else "cpu"
vocab = json.load(open(args.vocab))
net = RunNet(vocab).to(dev); load_grown(net, torch.load(args.init, map_location=dev))
d = load([args.data])
runs = np.unique(d["run_idx"])
test = np.array([zlib.crc32(str(r).encode()) % 5 == 0 for r in d["run_idx"]])
tr, te = np.where(~test)[0], np.where(test)[0]


def evaluate():
    net.eval()
    with torch.no_grad():
        logits, _ = net(*batch(d, te, dev))
        pred = logits.argmax(-1).cpu().numpy()
        nc = d["cand_mask"][te].sum(1).astype(int) - 1
    a = d["a"][te]
    return {"acc": float((pred == a).mean()), "pred_skip": float((pred == nc).mean()), "human_skip": float((a == nc).mean())}


print(json.dumps({"train": len(tr), "test": len(te), "before": evaluate()}))
opt = torch.optim.AdamW(net.parameters(), lr=args.lr, weight_decay=0.05)
rng = np.random.default_rng(0)
best, best_state = -1, None
for ep in range(args.epochs):
    net.train()
    perm = tr[rng.permutation(len(tr))]
    for i in range(0, len(perm), 128):
        idx = np.sort(perm[i:i + 128])
        logits, _ = net(*batch(d, idx, dev))
        loss = F.cross_entropy(logits, torch.from_numpy(d["a"][idx]).to(dev))
        opt.zero_grad(set_to_none=True); loss.backward(); torch.nn.utils.clip_grad_norm_(net.parameters(), 0.5); opt.step()
    ev = evaluate()
    if ev["acc"] > best: best, best_state = ev["acc"], {k: v.detach().clone() for k, v in net.state_dict().items()}
    if ep % 5 == 4: print(json.dumps({"epoch": ep + 1, **ev}))
net.load_state_dict(best_state)
torch.save(net.state_dict(), args.out)
print(json.dumps({"best_acc": best, "final": evaluate()}))
