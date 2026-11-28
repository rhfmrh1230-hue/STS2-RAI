"""Imitation + value pre-training on bot-generated combat decisions.

usage: .venv/bin/python ml/train_imitation.py DATA_DIR VOCAB_JSON OUT_DIR [--epochs N]
"""
import argparse
import json
import os
import time

import numpy as np
import torch
import torch.nn.functional as F

from sts2ml.data import load_dir, to_tensors
from sts2ml.model import INPUTS, Net, load_compatible, load_vocab


def evaluate(net, arrays, idx, device, bs=2048):
    net.eval()
    n = c = 0
    vloss = 0.0
    probs, wins = [], []
    with torch.no_grad():
        for i in range(0, len(idx), bs):
            b = to_tensors(arrays, idx[i:i + bs], device)
            logits, vw, vh, _ = net(b)
            c += (logits.argmax(-1) == b["label"]).sum().item()
            n += len(b["label"])
            vloss += F.binary_cross_entropy_with_logits(vw, b["won"], reduction="sum").item()
            probs.append(torch.sigmoid(vw).cpu().numpy())
            wins.append(b["won"].cpu().numpy())
    p, w = np.concatenate(probs), np.concatenate(wins)
    # calibration: bins of predicted win probability vs actual frequency
    bins = np.clip((p * 10).astype(int), 0, 9)
    calib = [(f"{k / 10:.1f}-{(k + 1) / 10:.1f}", int((bins == k).sum()), float(w[bins == k].mean()) if (bins == k).any() else None)
             for k in range(10)]
    brier = float(((p - w) ** 2).mean())
    net.train()
    return {"policy_acc": c / max(1, n), "value_bce": vloss / max(1, n), "brier": brier, "calibration": calib, "n": n}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("data"); ap.add_argument("vocab"); ap.add_argument("out")
    ap.add_argument("--epochs", type=int, default=12); ap.add_argument("--bs", type=int, default=512)
    ap.add_argument("--lr", type=float, default=3e-4); ap.add_argument("--value_w", type=float, default=0.25)
    ap.add_argument("--wd", type=float, default=0.02)
    ap.add_argument("--init", default=None)
    ap.add_argument("--arch", default="mlp", choices=["mlp", "tf"])
    ap.add_argument("--hard_w", type=float, default=1.0, help="loss weight of elite/boss decisions")
    args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True)
    device = "cuda" if torch.cuda.is_available() else "cpu"
    meta, arrays = load_dir(args.data)
    split = np.asarray(arrays["split"])
    train_idx, test_idx = np.where(split == 0)[0], np.where(split == 1)[0]
    if len(test_idx) == 0 and "combat" in arrays:  # data without a split (self-play / explore): hold out 10% of combats
        held = (np.asarray(arrays["combat"]) % 10) == 0
        train_idx, test_idx = np.where(~held)[0], np.where(held)[0]
    if len(test_idx) == 0:  # tiny smoke datasets
        test_idx = train_idx
    print(f"samples {meta['samples']} train {len(train_idx)} test {len(test_idx)} device {device}")
    if args.arch == "tf":
        from sts2ml.model_tf import TfNet
        net = TfNet(load_vocab(args.vocab)).to(device)
    else:
        net = Net(load_vocab(args.vocab)).to(device)
    print(f"arch {args.arch}: {sum(p.numel() for p in net.parameters()) / 1e6:.2f}M parameters")
    if args.init:
        load_compatible(net, torch.load(args.init, map_location=device))
    opt = torch.optim.AdamW(net.parameters(), lr=args.lr, weight_decay=args.wd)
    steps = args.epochs * (len(train_idx) // args.bs + 1)
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=args.lr, total_steps=steps)
    rng = np.random.default_rng(0)
    best = None
    best_pol = best_val = None
    for ep in range(args.epochs):
        t0 = time.time()
        perm = rng.permutation(train_idx)
        tot = {"pl": 0.0, "vl": 0.0, "n": 0}
        for i in range(0, len(perm), args.bs):
            b = to_tensors(arrays, np.sort(perm[i:i + args.bs]), device)
            logits, vw, vh, _ = net(b)
            # elite/boss decisions weigh more (g[8], g[9] are the room flags)
            w = 1 + (args.hard_w - 1) * (b["g"][:, 8] + b["g"][:, 9]).clamp(0, 1)
            pl = (F.cross_entropy(logits, b["label"], reduction="none") * w).sum() / w.sum()
            vl = ((F.binary_cross_entropy_with_logits(vw, b["won"], reduction="none")
                   + 0.5 * F.binary_cross_entropy_with_logits(vh, b["hpfrac"], reduction="none")) * w).sum() / w.sum()
            loss = pl + args.value_w * vl
            opt.zero_grad(set_to_none=True)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(net.parameters(), 1.0)
            opt.step(); sched.step()
            k = len(b["label"]); tot["pl"] += pl.item() * k; tot["vl"] += vl.item() * k; tot["n"] += k
        ev = evaluate(net, arrays, test_idx, device)
        print(f"epoch {ep + 1:2d}  train policy {tot['pl'] / tot['n']:.3f} value {tot['vl'] / tot['n']:.3f} | "
              f"test acc {ev['policy_acc']:.3f} value_bce {ev['value_bce']:.3f} brier {ev['brier']:.4f}  ({time.time() - t0:.0f}s)", flush=True)
        # select on policy accuracy minus a penalty for poorly calibrated values
        ev["score"] = ev["policy_acc"] - 2.0 * ev["brier"]
        ev["epoch"] = ep + 1
        if best is None or ev["score"] > best["score"]:
            best = ev
            torch.save(net.state_dict(), os.path.join(args.out, "model.pt"))
        # separate best checkpoints: policy and value peak at different epochs on small data
        if best_pol is None or ev["policy_acc"] > best_pol:
            best_pol = ev["policy_acc"]; torch.save(net.state_dict(), os.path.join(args.out, "model_policy.pt"))
        if best_val is None or ev["brier"] < best_val:
            best_val = ev["brier"]; torch.save(net.state_dict(), os.path.join(args.out, "model_value.pt"))
    json.dump(best, open(os.path.join(args.out, "eval.json"), "w"), indent=1)
    print("best:", json.dumps({k: v for k, v in best.items() if k != "calibration"}))
    print("calibration (pred bin, n, actual win rate):")
    for row in best["calibration"]:
        print("  ", row)


if __name__ == "__main__":
    main()
