"""Policy/value network over the C# Featurizer tensors (see sim/Sts2Sim/Learning/Featurizer.cs)."""
import json

import torch
import torch.nn as nn
import torch.nn.functional as F

STATE_INPUTS = ["g", "ch", "relics", "potions", "hand_c", "hand_t", "hand_f", "bag_c", "bag_n",
                "unit_m", "unit_f", "unit_ib", "unit_pc", "unit_pa", "unit_mask", "sel_o", "sel_f"]
CAND_INPUTS = ["cand_t", "cand_h", "cand_u", "cand_p", "cand_ch", "cand_mask"]
INPUTS = STATE_INPUTS + CAND_INPUTS


def mlp(i, h, o, n=2, drop=0.1):
    layers, d = [], i
    for _ in range(n - 1):
        layers += [nn.Linear(d, h), nn.GELU(), nn.Dropout(drop)]
        d = h
    layers.append(nn.Linear(d, o))
    return nn.Sequential(*layers)


def masked_pool(x, mask):
    """x: [B,N,D], mask: [B,N] -> mean and max over valid items -> [B,2D]"""
    m = mask.unsqueeze(-1)
    s = (x * m).sum(1) / m.sum(1).clamp(min=1.0)
    mx = (x + (m - 1.0) * 1e4).max(1).values
    mx = torch.where(m.sum(1) > 0, mx, torch.zeros_like(mx))
    return torch.cat([s, mx], -1)


class Net(nn.Module):
    def __init__(self, vocab: dict, d=128):
        super().__init__()
        nc, npw, nm = len(vocab["cards"]) + 1, len(vocab["powers"]) + 1, len(vocab["monsters"]) + 1
        nr, npo, nch = len(vocab["relics"]) + 1, len(vocab["potions"]) + 1, len(vocab["characters"]) + 1
        self.card = nn.Embedding(nc, 48, padding_idx=0)
        self.power = nn.Embedding(npw, 24, padding_idx=0)
        self.monster = nn.Embedding(nm, 32, padding_idx=0)
        self.relic = nn.Embedding(nr, 24, padding_idx=0)
        self.potion = nn.Embedding(npo, 24, padding_idx=0)
        self.char = nn.Embedding(nch, 8)
        self.ctype = nn.Embedding(12, 8)
        self.atype = nn.Embedding(8, 16)
        self.hand_enc = mlp(48 + 8 + 5, d, d)
        self.unit_enc = mlp(32 + 8 + 15 + 24, d, d)
        state_in = 19 + 8 + 24 + 24 + 2 * d + 3 * 48 + 2 * d + d + 48 + 3
        self.state_norm = nn.LayerNorm(state_in)
        self.state_enc = mlp(state_in, 2 * d, 2 * d, n=3)
        self.cand_enc = mlp(16 + d + d + 24 + 48, d, d)
        self.score = mlp(2 * d + d, d, 1)
        # value heads: [win logit, hp-fraction logit, return (won*(1+0.5hp) - future potion costs)]
        self.value = mlp(2 * d, d, 3, drop=0.3)
        self.d = d

    def forward(self, x: dict):
        B = x["g"].shape[0]
        # hand
        hc = self.card(x["hand_c"])                                     # B,H,48
        hv = self.hand_enc(torch.cat([hc, self.ctype(x["hand_t"]), x["hand_f"]], -1))  # B,H,d
        hmask = x["hand_f"][..., 4]
        # piles: count-weighted bags
        bags = (self.card(x["bag_c"]) * x["bag_n"].unsqueeze(-1)).sum(2)  # B,3,48
        # units with power bags
        pw = (self.power(x["unit_pc"]) * x["unit_pa"].unsqueeze(-1)).sum(2)  # B,U,24
        uv = self.unit_enc(torch.cat([self.monster(x["unit_m"]), x["unit_f"], x["unit_ib"], pw], -1))  # B,U,d
        umask = x["unit_mask"]
        enemy = umask * x["unit_f"][..., 1]
        player_unit = uv[:, 0]
        relics = self.relic(x["relics"]).sum(1)
        potions = self.potion(x["potions"]).sum(1)
        sel = self.card(x["sel_o"])                                      # B,O,48
        s = torch.cat([x["g"], self.char(x["ch"][:, 0]), relics, potions, masked_pool(hv, hmask),
                       bags.reshape(B, -1), masked_pool(uv, enemy), player_unit, sel.sum(1), x["sel_f"]], -1)
        s = self.state_enc(self.state_norm(s))                           # B,2d
        # candidates
        zero_h = torch.zeros(B, 1, self.d, device=hv.device)
        hv_pad = torch.cat([hv, zero_h], 1)                              # index H = none
        uv_pad = torch.cat([uv, zero_h], 1)                              # index U = none
        pot_ids = torch.cat([x["potions"], torch.zeros(B, 1, dtype=x["potions"].dtype, device=hv.device)], 1)
        ch = x["cand_h"].clamp(0, hv_pad.shape[1] - 1)
        cu = x["cand_u"].clamp(0, uv_pad.shape[1] - 1)
        cp = x["cand_p"].clamp(0, pot_ids.shape[1] - 1)
        gh = torch.gather(hv_pad, 1, ch.unsqueeze(-1).expand(-1, -1, self.d))
        gu = torch.gather(uv_pad, 1, cu.unsqueeze(-1).expand(-1, -1, self.d))
        gp = self.potion(torch.gather(pot_ids, 1, cp))
        gc = torch.bmm(x["cand_ch"], sel)                                # B,C,48
        cv = self.cand_enc(torch.cat([self.atype(x["cand_t"]), gh, gu, gp, gc], -1))
        logits = self.score(torch.cat([s.unsqueeze(1).expand(-1, cv.shape[1], -1), cv], -1)).squeeze(-1)
        logits = logits.masked_fill(x["cand_mask"] <= 0, -1e9)
        v = self.value(s)
        return logits, v[:, 0], v[:, 1], v[:, 2]                         # policy logits, win logit, hp-frac logit, return


def load_compatible(net, state_dict):
    """Load a checkpoint, skipping tensors whose shape changed (e.g. a value head that gained an output)."""
    own = net.state_dict()
    skipped = []
    for k, v in state_dict.items():
        if k not in own:
            skipped.append(k)
        elif own[k].shape == v.shape:
            own[k] = v
        elif own[k].dim() == v.dim() and own[k].shape[0] > v.shape[0] and own[k].shape[1:] == v.shape[1:]:
            own[k][: v.shape[0]] = v          # head gained outputs: keep the old ones, new rows stay initialised
            skipped.append(k + " (partial)")
        else:
            skipped.append(k)
    net.load_state_dict(own)
    return skipped


def load_vocab(path):
    return json.load(open(path))
