"""Expert-iteration update: distil one-ply search targets into the policy, TD(lambda) targets into the value heads.

Policy: soft cross-entropy to pi = softmax(Q/tau) recorded by the C# search during self-play.
Value (per combat, backwards from the end, bootstrapping on the generator network's predictions):
  win  target T_w(t) = (1-lam) * P_win(s_{t+1}) + lam * T_w(t+1),          T_w(last) = won
  hp   target T_h(t) = (1-lam) * E_hp(s_{t+1})  + lam * T_h(t+1),          T_h(last) = hpEnd/maxHp
  ret  target T_r(t) = r_t + (1-lam) * V(s_{t+1}) + lam * T_r(t+1),       T_r(last) = r_last + won*(1+0.5*hpfrac)
  where r_t is the immediate reward (potion cost) and V = P_win + 0.5 * E_hp.

usage: python ml/xit_train.py --data DIR[,DIR...] --vocab VOCAB --init MODEL_PT --out MODEL_PT
"""
import argparse
import json

import numpy as np
import torch
import torch.nn.functional as F

from sts2ml.data import load_dir, to_tensors
from sts2ml.model import Net, load_compatible, load_vocab


def td_targets(net, arrays, device, lam):
    n = len(arrays["label"])
    pw = np.zeros(n, np.float32); ph = np.zeros(n, np.float32)
    net.eval()
    with torch.no_grad():
        for i in range(0, n, 2048):
            idx = np.arange(i, min(n, i + 2048))
            _, w, h, _ = net(to_tensors(arrays, idx, device))
            pw[idx] = torch.sigmoid(w).cpu().numpy(); ph[idx] = torch.sigmoid(h).cpu().numpy()
    combat = np.asarray(arrays["combat"]); step = np.asarray(arrays["step"])
    won = np.asarray(arrays["won"], np.float32); hpf = np.asarray(arrays["hpfrac"], np.float32)
    r = np.asarray(arrays["rstep"], np.float32) if "rstep" in arrays else np.zeros(n, np.float32)
    order = np.lexsort((step, combat))
    tw = np.zeros(n, np.float32); th = np.zeros(n, np.float32); tr = np.zeros(n, np.float32)
    for k in range(n - 1, -1, -1):
        i = order[k]
        last = k == n - 1 or combat[order[k + 1]] != combat[i]
        if last:
            tw[i], th[i] = won[i], hpf[i]
            tr[i] = r[i] + won[i] * (1 + 0.5 * hpf[i])
        else:
            j = order[k + 1]
            tw[i] = (1 - lam) * pw[j] + lam * tw[j]
            th[i] = (1 - lam) * ph[j] + lam * th[j]
            tr[i] = r[i] + (1 - lam) * (pw[j] + 0.5 * ph[j]) + lam * tr[j]
    return tw, th, tr


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--data", required=True); ap.add_argument("--vocab", required=True)
    ap.add_argument("--init", required=True); ap.add_argument("--out", required=True)
    ap.add_argument("--epochs", type=int, default=2); ap.add_argument("--bs", type=int, default=512)
    ap.add_argument("--lr", type=float, default=3e-4); ap.add_argument("--vw", type=float, default=1.0)
    ap.add_argument("--lam", type=float, default=0.8)
    args = ap.parse_args()
    device = "cuda" if torch.cuda.is_available() else "cpu"
    net = Net(load_vocab(args.vocab)).to(device)
    load_compatible(net, torch.load(args.init, map_location=device))

    sets = []
    for d in args.data.split(","):
        _, arr = load_dir(d)
        tw, th, tr = td_targets(net, arr, device, args.lam)
        sets.append((arr, tw, th, tr))
    total = sum(len(s[0]["label"]) for s in sets)
    opt = torch.optim.AdamW(net.parameters(), lr=args.lr, weight_decay=0.01)
    rng = np.random.default_rng()
    net.train()
    log = {"samples": total, "sets": len(sets)}
    for ep in range(args.epochs):
        batches = [(si, np.sort(p[i:i + args.bs])) for si, s in enumerate(sets)
                   for p in [rng.permutation(len(s[0]["label"]))] for i in range(0, len(p), args.bs)]
        rng.shuffle(batches)
        pls, vls, ents = [], [], []
        for si, idx in batches:
            arr, tw, th, tr = sets[si]
            b = to_tensors(arr, idx, device)
            logits, w, h, ret = net(b)
            logp = F.log_softmax(logits, -1)
            pi = b["pi"]
            pl = -(pi * logp.clamp(min=-30)).sum(-1).mean()
            Tw = torch.from_numpy(tw[idx]).to(device); Th = torch.from_numpy(th[idx]).to(device); Tr = torch.from_numpy(tr[idx]).to(device)
            vl = F.binary_cross_entropy_with_logits(w, Tw) + 0.5 * F.binary_cross_entropy_with_logits(h, Th) + F.mse_loss(ret, Tr)
            loss = pl + args.vw * vl
            opt.zero_grad(set_to_none=True)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(net.parameters(), 1.0)
            opt.step()
            with torch.no_grad():
                ents.append(float(-(logp.exp() * logp.clamp(min=-30)).sum(-1).mean()))
            pls.append(pl.item()); vls.append(vl.item())
        log[f"epoch{ep + 1}"] = {"policy_ce": float(np.mean(pls)), "value": float(np.mean(vls)), "entropy": float(np.mean(ents))}
    torch.save(net.state_dict(), args.out)
    print(json.dumps(log))


if __name__ == "__main__":
    main()
