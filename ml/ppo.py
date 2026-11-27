"""One PPO update from on-policy self-play data (written by the C# `selfplay` mode and featurized).

Reward per combat (terminal only): won * (1 + 0.5 * hpEnd/maxHp). Baseline: value heads of the behaviour network,
V = sigmoid(win) + 0.5 * sigmoid(hp). An auxiliary imitation loss on teacher data keeps the policy anchored.

usage: python ml/ppo.py --sp SELFPLAY_FEAT_DIR --teacher TEACHER_FEAT_DIR --vocab VOCAB --init MODEL_PT --out MODEL_PT
"""
import argparse
import json
import time

import numpy as np
import torch
import torch.nn.functional as F

from sts2ml.data import load_dir, to_tensors
from sts2ml.model import Net, load_compatible, load_vocab


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--sp", required=True); ap.add_argument("--teacher"); ap.add_argument("--vocab", required=True)
    ap.add_argument("--init", required=True); ap.add_argument("--out", required=True)
    ap.add_argument("--epochs", type=int, default=3); ap.add_argument("--bs", type=int, default=512)
    ap.add_argument("--lr", type=float, default=1e-4); ap.add_argument("--clip", type=float, default=0.2)
    ap.add_argument("--ent", type=float, default=0.01); ap.add_argument("--vw", type=float, default=0.5)
    ap.add_argument("--imit", type=float, default=0.1); ap.add_argument("--max_kl", type=float, default=0.03)
    ap.add_argument("--hp_w", type=float, default=0.5)
    args = ap.parse_args()
    device = "cuda" if torch.cuda.is_available() else "cpu"

    net = Net(load_vocab(args.vocab)).to(device)
    load_compatible(net, torch.load(args.init, map_location=device))
    _, sp = load_dir(args.sp)
    n = len(sp["label"])
    won = np.asarray(sp["won"], dtype=np.float32)
    hpf = np.asarray(sp["hpfrac"], dtype=np.float32)
    ret = won * (1 + args.hp_w * hpf)
    if "rstep" in sp:  # immediate rewards (potion costs): add the rest of the combat's costs from each decision on
        r = np.asarray(sp["rstep"], np.float32)
        combat = np.asarray(sp["combat"]); step = np.asarray(sp["step"])
        order = np.lexsort((step, combat))
        future = np.zeros(n, np.float32)
        acc, prev_c = 0.0, None
        for k in range(n - 1, -1, -1):
            i = order[k]
            if combat[i] != prev_c:
                acc, prev_c = 0.0, combat[i]
            acc += r[i]
            future[i] = acc
        ret = ret + future

    # behaviour-policy baseline (value heads of the network that generated the data)
    net.eval()
    base = np.zeros(n, dtype=np.float32)
    with torch.no_grad():
        for i in range(0, n, 2048):
            idx = np.arange(i, min(n, i + 2048))
            b = to_tensors(sp, idx, device)
            _, vw, vh, _ = net(b)
            base[idx] = (torch.sigmoid(vw) + args.hp_w * torch.sigmoid(vh)).cpu().numpy()
    adv = ret - base
    adv_n = (adv - adv.mean()) / (adv.std() + 1e-6)

    teacher = None
    if args.teacher and args.imit > 0:
        _, teacher = load_dir(args.teacher)
        t_train = np.where(np.asarray(teacher["split"]) == 0)[0]

    opt = torch.optim.AdamW(net.parameters(), lr=args.lr, weight_decay=0.01)
    rng = np.random.default_rng(int(time.time()))
    stats = {"samples": n, "combats": int(len(np.unique(np.asarray(sp["combat"])))), "win_rate": float(won[np.asarray(sp["step"]) == 0].mean()),
             "mean_return": float(ret.mean()), "mean_baseline": float(base.mean())}
    net.train()
    stopped = False
    for ep in range(args.epochs):
        perm = rng.permutation(n)
        kls, pls, vls, ents = [], [], [], []
        for i in range(0, n, args.bs):
            idx = np.sort(perm[i:i + args.bs])
            b = to_tensors(sp, idx, device)
            logits, vw, vh, _ = net(b)
            logp_all = F.log_softmax(logits, -1)
            logp = logp_all.gather(1, b["label"].unsqueeze(1)).squeeze(1)
            ratio = torch.exp(logp - b["lp"])
            a = torch.from_numpy(adv_n[idx]).to(device)
            pl = -torch.min(ratio * a, torch.clamp(ratio, 1 - args.clip, 1 + args.clip) * a).mean()
            p_all = logp_all.exp()
            ent = -(p_all * logp_all.clamp(min=-30)).sum(-1).mean()
            vl = F.binary_cross_entropy_with_logits(vw, b["won"]) + 0.5 * F.binary_cross_entropy_with_logits(vh, b["hpfrac"])
            loss = pl + args.vw * vl - args.ent * ent
            if teacher is not None:
                ti = np.sort(rng.choice(t_train, size=min(args.bs, len(t_train)), replace=False))
                tb = to_tensors(teacher, ti, device)
                tl, _, _, _ = net(tb)
                loss = loss + args.imit * F.cross_entropy(tl, tb["label"])
            opt.zero_grad(set_to_none=True)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(net.parameters(), 0.5)
            opt.step()
            with torch.no_grad():
                kls.append(float((b["lp"] - logp).mean()))
            pls.append(pl.item()); vls.append(vl.item()); ents.append(ent.item())
        stats[f"epoch{ep + 1}"] = {"kl": float(np.mean(kls)), "policy": float(np.mean(pls)), "value": float(np.mean(vls)), "entropy": float(np.mean(ents))}
        if np.mean(kls) > args.max_kl:
            stats["early_stop_epoch"] = ep + 1
            stopped = True
            break
    torch.save(net.state_dict(), args.out)
    print(json.dumps(stats))


if __name__ == "__main__":
    main()
