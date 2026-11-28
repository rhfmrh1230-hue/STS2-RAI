"""Transformer variant of the combat net: every hand card, unit (player/enemies), pile, relic and potion is a token,
and self-attention lets them interact directly (card-card synergies, card-enemy, power-card). Same inputs/outputs as
model.Net so training/export code is shared (select with --arch tf)."""
import torch
import torch.nn as nn

from .model import mlp


class TfNet(nn.Module):
    def __init__(self, vocab: dict, d=128, layers=3, heads=4):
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
        self.kind = nn.Embedding(8, d)  # token type: global, hand, unit, pile, relic, potion, select
        self.p_global = nn.Linear(19 + 8, d)
        self.p_hand = nn.Linear(48 + 8 + 5, d)
        self.p_unit = nn.Linear(32 + 8 + 15 + 24, d)
        self.p_pile = nn.Linear(48 + 1, d)
        self.p_relic = nn.Linear(24, d)
        self.p_potion = nn.Linear(24, d)
        self.p_sel = nn.Linear(48 + 3, d)
        enc = nn.TransformerEncoderLayer(d, heads, 2 * d, dropout=0.1, activation="gelu", batch_first=True, norm_first=True)
        self.tf = nn.TransformerEncoder(enc, layers, enable_nested_tensor=False)
        self.out_norm = nn.LayerNorm(d)
        self.state = mlp(d, 2 * d, 2 * d)
        self.cand_enc = mlp(16 + d + d + 24 + 48, d, d)
        self.score = mlp(2 * d + d, d, 1)
        self.value = mlp(2 * d, d, 3, drop=0.3)
        self.d = d

    def forward(self, x: dict):
        B = x["g"].shape[0]
        dev = x["g"].device
        hc = self.card(x["hand_c"])
        hand = self.p_hand(torch.cat([hc, self.ctype(x["hand_t"]), x["hand_f"]], -1))            # B,H,d
        hmask = x["hand_f"][..., 4] > 0
        pw = (self.power(x["unit_pc"]) * x["unit_pa"].unsqueeze(-1)).sum(2)
        unit = self.p_unit(torch.cat([self.monster(x["unit_m"]), x["unit_f"], x["unit_ib"], pw], -1))  # B,U,d
        umask = x["unit_mask"] > 0
        pile_cards = (self.card(x["bag_c"]) * x["bag_n"].unsqueeze(-1)).sum(2)                    # B,3,48
        pile = self.p_pile(torch.cat([pile_cards, x["bag_n"].sum(2, keepdim=True) / 10], -1))      # B,3,d
        rel = self.p_relic(self.relic(x["relics"]))                                                # B,R,d
        rmask = x["relics"] > 0
        pot = self.p_potion(self.potion(x["potions"]))
        pmask = x["potions"] > 0
        sel = self.card(x["sel_o"])
        selt = self.p_sel(torch.cat([sel.sum(1), x["sel_f"]], -1)).unsqueeze(1)                   # B,1,d
        glob = self.p_global(torch.cat([x["g"], self.char(x["ch"][:, 0])], -1)).unsqueeze(1)      # B,1,d
        parts = [(glob, 0, torch.ones(B, 1, dtype=torch.bool, device=dev)), (hand, 1, hmask), (unit, 2, umask),
                 (pile, 3, torch.ones(B, 3, dtype=torch.bool, device=dev)), (rel, 4, rmask), (pot, 5, pmask),
                 (selt, 6, x["sel_f"][:, :1] > 0)]
        toks = torch.cat([t + self.kind.weight[k] for t, k, _ in parts], 1)
        mask = torch.cat([m for _, _, m in parts], 1)
        h = self.out_norm(self.tf(toks, src_key_padding_mask=~mask))
        nh, nu = hand.shape[1], unit.shape[1]
        hv, uv = h[:, 1:1 + nh], h[:, 1 + nh:1 + nh + nu]
        s = self.state(h[:, 0])                                                                     # global token = summary
        zero_h = torch.zeros(B, 1, self.d, device=dev)
        hv_pad = torch.cat([hv, zero_h], 1)
        uv_pad = torch.cat([uv, zero_h], 1)
        pot_ids = torch.cat([x["potions"], torch.zeros(B, 1, dtype=x["potions"].dtype, device=dev)], 1)
        ch = x["cand_h"].clamp(0, hv_pad.shape[1] - 1)
        cu = x["cand_u"].clamp(0, uv_pad.shape[1] - 1)
        cp = x["cand_p"].clamp(0, pot_ids.shape[1] - 1)
        gh = torch.gather(hv_pad, 1, ch.unsqueeze(-1).expand(-1, -1, self.d))
        gu = torch.gather(uv_pad, 1, cu.unsqueeze(-1).expand(-1, -1, self.d))
        gp = self.potion(torch.gather(pot_ids, 1, cp))
        gc = torch.bmm(x["cand_ch"], sel)
        cv = self.cand_enc(torch.cat([self.atype(x["cand_t"]), gh, gu, gp, gc], -1))
        logits = self.score(torch.cat([s.unsqueeze(1).expand(-1, cv.shape[1], -1), cv], -1)).squeeze(-1)
        logits = logits.masked_fill(x["cand_mask"] <= 0, -1e9)
        v = self.value(s)
        return logits, v[:, 0], v[:, 1], v[:, 2]
