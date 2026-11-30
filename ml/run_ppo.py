"""Run-level (out-of-combat) policy/value net and its PPO update.

Tensors come straight from the C# RunFeatures (sim/Sts2Sim/Runs/RunLearning.cs); token layout must match it.
Return per run: floor_reached/50 + won. Every decision in a run gets that return; advantage = return - V(s).

usage:
  python ml/run_ppo.py init  --vocab VOCAB --out MODEL_PT
  python ml/run_ppo.py update --data DIR --vocab VOCAB --init MODEL_PT --out MODEL_PT
  python ml/run_ppo.py export --vocab VOCAB --init MODEL_PT --out MODEL_ONNX
  python ml/run_ppo.py sil --sil WINPATH_DIR [--data DIR] --vocab VOCAB --init MODEL_PT --out MODEL_PT
      self-imitation: cross-entropy on the decisions of won (Go-Explore) branches, plus a PPO step on --data if given
"""
import argparse
import glob
import gzip
import json

import numpy as np
import torch
import os
import torch.nn as nn
import torch.nn.functional as F

G, DECK, RELICS, POTIONS, CANDS, CANDF = 24, 64, 40, 5, 32, 8
NAMES = ["g", "ch", "deck_c", "deck_n", "relics", "potions", "cand_tok", "cand_f", "cand_mask"]
SHAPES = {"g": (G,), "ch": (1,), "deck_c": (DECK,), "deck_n": (DECK, 2), "relics": (RELICS,), "potions": (POTIONS,),
          "cand_tok": (CANDS,), "cand_f": (CANDS, CANDF), "cand_mask": (CANDS,)}
INTS = {"ch", "deck_c", "relics", "potions", "cand_tok"}


def token_count(vocab):
    relic_base = len(vocab["cards"]) + 1
    potion_base = relic_base + len(vocab["relics"]) + 1
    room_base = potion_base + len(vocab["potions"]) + 1
    event_base = room_base + 16 + 32 + 16
    encounter_base = event_base + 2048 + 1
    return encounter_base + len(vocab.get("encounters", {})) + 1


def mlp(i, h, o, n=2, drop=0.1):
    layers, d = [], i
    for _ in range(n - 1):
        layers += [nn.Linear(d, h), nn.GELU(), nn.Dropout(drop)]
        d = h
    layers.append(nn.Linear(d, o))
    return nn.Sequential(*layers)


class RunNet(nn.Module):
    def __init__(self, vocab, d=128):
        super().__init__()
        self.tok = nn.Embedding(token_count(vocab), 48, padding_idx=0)
        self.char = nn.Embedding(len(vocab["characters"]) + 1, 8)
        state_in = G + 8 + 96 + 48 + 48
        self.norm = nn.LayerNorm(state_in)
        self.state = mlp(state_in, 2 * d, 2 * d, n=3)
        self.cand = mlp(48 + CANDF, d, d)
        self.score = mlp(2 * d + d, d, 1)
        self.value = mlp(2 * d, d, 1, drop=0.2)

    def forward(self, g, ch, deck_c, deck_n, relics, potions, cand_tok, cand_f, cand_mask):
        de = self.tok(deck_c)                                              # B,D,48
        deck = torch.cat([(de * deck_n[..., :1]).sum(1), (de * deck_n[..., 1:]).sum(1)], -1)
        s = torch.cat([g, self.char(ch[:, 0]), deck, self.tok(relics).sum(1), self.tok(potions).sum(1)], -1)
        s = self.state(self.norm(s))
        c = self.cand(torch.cat([self.tok(cand_tok), cand_f], -1))
        logits = self.score(torch.cat([s.unsqueeze(1).expand(-1, c.shape[1], -1), c], -1)).squeeze(-1)
        logits = logits.masked_fill(cand_mask <= 0, -1e9)
        return logits, self.value(s).squeeze(-1)


def load_grown(net, state_dict):
    """Load a checkpoint whose token table may be smaller (new token kinds appended): copy the old rows."""
    own = net.state_dict()
    for k, v in state_dict.items():
        if k in own and own[k].shape == v.shape:
            own[k] = v
        elif k in own and own[k].dim() == v.dim() and own[k].shape[0] > v.shape[0] and own[k].shape[1:] == v.shape[1:]:
            own[k][: v.shape[0]] = v
    net.load_state_dict(own)


def load(paths):
    cols = {n: [] for n in NAMES}
    a, lp, ret, run, won = [], [], [], [], []
    for p in paths:
        with gzip.open(p, "rt") as f:
            for line in f:
                r = json.loads(line)
                for n in NAMES:
                    cols[n].append(r[n])
                a.append(r["a"]); lp.append(r["lp"]); ret.append(r["ret"]); run.append(r["run"]); won.append(r["won"])
    out = {n: np.asarray(cols[n], dtype=np.int64 if n in INTS else np.float32).reshape((-1,) + SHAPES[n]) for n in NAMES}
    out["a"] = np.asarray(a, np.int64); out["lp"] = np.asarray(lp, np.float32); out["ret"] = np.asarray(ret, np.float32)
    out["won"] = np.asarray(won, np.float32)
    _, out["run_idx"] = np.unique(np.asarray(run), return_inverse=True)
    return out


def batch(d, idx, device):
    return [torch.from_numpy(d[n][idx]).to(device) for n in NAMES]


class RunTfNet(nn.Module):
    """Transformer run net: one token per global state, deck card (with counts), relic / context, potion and candidate;
    self-attention over all of them, so a candidate card can attend to the deck it would join. Same inputs/outputs as RunNet."""

    def __init__(self, vocab, d=128, layers=3, heads=4):
        super().__init__()
        self.tok = nn.Embedding(token_count(vocab), 48, padding_idx=0)
        self.char = nn.Embedding(len(vocab["characters"]) + 1, 8)
        self.kind = nn.Embedding(5, d)  # global, deck, relic, potion, candidate
        self.p_global = nn.Linear(G + 8, d)
        self.p_deck = nn.Linear(48 + 2, d)
        self.p_relic = nn.Linear(48, d)
        self.p_potion = nn.Linear(48, d)
        self.p_cand = nn.Linear(48 + CANDF, d)
        enc = nn.TransformerEncoderLayer(d, heads, 2 * d, dropout=0.1, activation="gelu", batch_first=True, norm_first=True)
        self.tf = nn.TransformerEncoder(enc, layers, enable_nested_tensor=False)
        self.out_norm = nn.LayerNorm(d)
        self.score = mlp(2 * d, d, 1)
        self.value = mlp(d, d, 1, drop=0.2)

    def forward(self, g, ch, deck_c, deck_n, relics, potions, cand_tok, cand_f, cand_mask):
        B = g.shape[0]
        glob = self.p_global(torch.cat([g, self.char(ch[:, 0])], -1)).unsqueeze(1)
        deck = self.p_deck(torch.cat([self.tok(deck_c), deck_n], -1))
        rel = self.p_relic(self.tok(relics))
        pot = self.p_potion(self.tok(potions))
        cand = self.p_cand(torch.cat([self.tok(cand_tok), cand_f], -1))
        parts = [glob, deck, rel, pot, cand]
        toks = torch.cat([t + self.kind.weight[k] for k, t in enumerate(parts)], 1)
        mask = torch.cat([torch.ones(B, 1, dtype=torch.bool, device=g.device), deck_c > 0, relics > 0, potions > 0, cand_mask > 0], 1)
        h = self.out_norm(self.tf(toks, src_key_padding_mask=~mask))
        hg, hc = h[:, 0], h[:, -cand_tok.shape[1]:]
        logits = self.score(torch.cat([hg.unsqueeze(1).expand(-1, hc.shape[1], -1), hc], -1)).squeeze(-1)
        logits = logits.masked_fill(cand_mask <= 0, -1e9)
        return logits, self.value(hg).squeeze(-1)


def make_run_net(vocab, sd=None, arch=None):
    """RunTfNet when arch == "tf" or the checkpoint is a transformer (keys "tf."), else RunNet; loads sd if given."""
    tf = arch == "tf" or (sd is not None and any(k.startswith("tf.") for k in sd))
    net = RunTfNet(vocab) if tf else RunNet(vocab)
    if sd is not None:
        load_grown(net, sd)
    return net


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd"); ap.add_argument("--vocab", required=True)
    ap.add_argument("--data"); ap.add_argument("--init"); ap.add_argument("--out", required=True)
    ap.add_argument("--epochs", type=int, default=4); ap.add_argument("--bs", type=int, default=512)
    ap.add_argument("--lr", type=float, default=3e-4); ap.add_argument("--clip", type=float, default=0.2)
    ap.add_argument("--ent", type=float, default=0.01); ap.add_argument("--vw", type=float, default=0.5)
    ap.add_argument("--max_kl", type=float, default=0.05)
    ap.add_argument("--sil"); ap.add_argument("--sil_w", type=float, default=1.0)
    args = ap.parse_args()
    vocab = json.load(open(args.vocab))
    device = "cuda" if torch.cuda.is_available() else "cpu"
    ap_arch = os.environ.get("RUN_ARCH")
    net = make_run_net(vocab, torch.load(args.init, map_location="cpu") if args.init else None, ap_arch).to(device)

    if args.cmd == "init":
        torch.save(net.state_dict(), args.out)
        return
    if args.cmd == "export":
        net.eval().cpu()
        dummy = [torch.zeros((2,) + SHAPES[n], dtype=torch.int64 if n in INTS else torch.float32) for n in NAMES]
        dummy[NAMES.index("cand_mask")][:, :2] = 1
        torch.onnx.export(net, tuple(dummy), args.out, input_names=NAMES, output_names=["logits", "value"],
                          dynamic_axes={n: {0: "batch"} for n in NAMES + ["logits", "value"]}, opset_version=17, dynamo=False)
        return

    if args.cmd == "sil":
        s = load(sorted(glob.glob(args.sil + "/*.jsonl.gz")))
        m = len(s["a"])
        opt = torch.optim.AdamW(net.parameters(), lr=args.lr, weight_decay=0.01)
        rng = np.random.default_rng()
        stats = {"sil_decisions": m, "sil_runs": int(s["run_idx"].max() + 1)}
        net.train()
        for ep in range(args.epochs):
            perm = rng.permutation(m); ces, accs = [], []
            for i in range(0, m, args.bs):
                idx = np.sort(perm[i:i + args.bs])
                logits, v = net(*batch(s, idx, device))
                a = torch.from_numpy(s["a"][idx]).to(device)
                ce = F.cross_entropy(logits, a)
                vl = F.mse_loss(v, torch.from_numpy(s["ret"][idx]).to(device))
                loss = args.sil_w * ce + args.vw * vl
                opt.zero_grad(set_to_none=True); loss.backward()
                torch.nn.utils.clip_grad_norm_(net.parameters(), 0.5); opt.step()
                ces.append(ce.item()); accs.append(float((logits.argmax(-1) == a).float().mean()))
            stats[f"epoch{ep + 1}"] = {"ce": float(np.mean(ces)), "acc": float(np.mean(accs))}
        torch.save(net.state_dict(), args.out)
        print(json.dumps(stats))
        return

    d = load(sorted(glob.glob(args.data + "/*.jsonl.gz")))
    n = len(d["a"])
    net.eval()
    base = np.zeros(n, np.float32)
    with torch.no_grad():
        for i in range(0, n, 4096):
            idx = np.arange(i, min(n, i + 4096))
            _, v = net(*batch(d, idx, device))
            base[idx] = v.cpu().numpy()
    adv = d["ret"] - base
    adv = (adv - adv.mean()) / (adv.std() + 1e-6)
    opt = torch.optim.AdamW(net.parameters(), lr=args.lr, weight_decay=0.01)
    rng = np.random.default_rng()
    runs = d["run_idx"].max() + 1
    first = np.zeros(runs, bool)
    stats = {"decisions": n, "runs": int(runs), "mean_return": float(np.mean([d["ret"][d["run_idx"] == k][0] for k in range(runs)])),
             "win_rate": float(np.mean([d["won"][d["run_idx"] == k][0] for k in range(runs)])), "value_mae_before": float(np.abs(d["ret"] - base).mean())}
    net.train()
    for ep in range(args.epochs):
        perm = rng.permutation(n)
        kls, pls, vls, ents = [], [], [], []
        for i in range(0, n, args.bs):
            idx = np.sort(perm[i:i + args.bs])
            logits, v = net(*batch(d, idx, device))
            logp_all = F.log_softmax(logits, -1)
            a = torch.from_numpy(d["a"][idx]).to(device)
            logp = logp_all.gather(1, a.unsqueeze(1)).squeeze(1)
            old = torch.from_numpy(d["lp"][idx]).to(device)
            ratio = torch.exp(logp - old)
            A = torch.from_numpy(adv[idx]).to(device)
            pl = -torch.min(ratio * A, torch.clamp(ratio, 1 - args.clip, 1 + args.clip) * A).mean()
            ent = -(logp_all.exp() * logp_all.clamp(min=-30)).sum(-1).mean()
            vl = F.mse_loss(v, torch.from_numpy(d["ret"][idx]).to(device))
            loss = pl + args.vw * vl - args.ent * ent
            opt.zero_grad(set_to_none=True); loss.backward()
            torch.nn.utils.clip_grad_norm_(net.parameters(), 0.5); opt.step()
            kls.append(float((old - logp).mean())); pls.append(pl.item()); vls.append(vl.item()); ents.append(ent.item())
        stats[f"epoch{ep + 1}"] = {"kl": float(np.mean(kls)), "value": float(np.mean(vls)), "entropy": float(np.mean(ents))}
        if np.mean(kls) > args.max_kl:
            stats["early_stop"] = ep + 1
            break
    torch.save(net.state_dict(), args.out)
    print(json.dumps(stats))


if __name__ == "__main__":
    main()
