"""Probe the run net's learned card preferences.

For recorded card-reward decisions (from run self-play data), substitute every card the character was offered somewhere in
the data and measure logit(card) - logit(skip) in that exact context; average per card and character.
usage: python ml/card_values.py RUN_DATA_DIR RUN_MODEL_PT VOCAB [min_contexts]
"""
import collections
import glob
import json
import sys

import numpy as np
import torch

sys.path.insert(0, "ml")
from run_ppo import NAMES, RunNet, load, token_count  # noqa: E402


def korean_names(path="_userdata/game_loc/localization/kor/cards.json"):
    """Official in-game Korean titles (extract with tools/pck_extract.py)."""
    try:
        loc = json.load(open(path, encoding="utf-8"))
        return {k[: -len(".title")]: v for k, v in loc.items() if k.endswith(".title")}
    except OSError:
        return {}


def main(data_dir, model_pt, vocab_path, min_ctx=30):
    vocab = json.load(open(vocab_path))
    kor = korean_names()
    card_name = {v: (f"{kor[k]}({k})" if k in kor else k) for k, v in vocab["cards"].items()}
    char_name = {v: k for k, v in vocab["characters"].items()}
    net = RunNet(vocab)
    net.load_state_dict(torch.load(model_pt, map_location="cpu"))
    net.eval()
    d = load(sorted(glob.glob(data_dir + "/*.jsonl.gz")))
    is_reward = d["g"][:, 18 + 1] == 1
    idx = np.where(is_reward)[0]
    skip_tok = 0
    # skip token = the last candidate in card-reward decisions; card tokens are < relic_base
    relic_base = len(vocab["cards"]) + 1
    offered = collections.defaultdict(set)
    for i in idx:
        n = int(d["cand_mask"][i].sum())
        for k in range(n):
            t = int(d["cand_tok"][i, k])
            if 0 < t < relic_base:
                offered[int(d["ch"][i, 0])].add(t)
    results = {}
    with torch.no_grad():
        for ch, cards in offered.items():
            ctx = idx[d["ch"][idx, 0] == ch]
            if len(ctx) == 0:
                continue
            cards = sorted(cards)
            scores = np.zeros((len(ctx), len(cards)), np.float32)
            for j, i in enumerate(ctx):
                n = int(d["cand_mask"][i].sum())
                b = {nm: torch.from_numpy(np.repeat(d[nm][i:i + 1], len(cards), 0)) for nm in NAMES}
                # candidate 0 = probe card (features: not upgraded), candidate n-1 = skip
                b["cand_tok"][:, 0] = torch.tensor(cards)
                b["cand_f"][:, 0] = 0
                logits, _ = net(*[b[nm] for nm in NAMES])
                scores[j] = (logits[:, 0] - logits[:, n - 1]).numpy()
            results[char_name.get(ch, ch)] = (len(ctx), {card_name.get(c, c): float(scores[:, k].mean()) for k, c in enumerate(cards)})
    char_kor = {}
    try:
        cl = json.load(open("_userdata/game_loc/localization/kor/characters.json", encoding="utf-8"))
        char_kor = {k.split(".")[0]: v for k, v in cl.items() if k.endswith(".title")}
    except OSError:
        pass
    for ch, (nctx, sc) in sorted(results.items()):
        ranked = sorted(sc.items(), key=lambda kv: -kv[1])
        print(f"== {char_kor.get(ch, ch)} ({ch}): {len(ranked)} cards over {nctx} reward contexts (score = logit vs skip; >0 preferred over skipping)")
        print("   best : " + ", ".join(f"{k} {v:+.2f}" for k, v in ranked[:10]))
        print("   worst: " + ", ".join(f"{k} {v:+.2f}" for k, v in ranked[-8:]))


if __name__ == "__main__":
    main(*sys.argv[1:])
