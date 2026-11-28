"""Turn fight-based reward evaluations (PROBE_MODE=rewardeval) into card-reward training labels for the run net.

Each option (offered cards, then skip) was played by the combat net against this act's boss, this act's elites and the
next act's elites/bosses (same encounters and shuffles for every option). Fight score: won -> 1 + 0.5*hp/maxHp,
lost -> 0.5*(1 - enemy HP left). Option score = weighted group means. Label = best option.
usage: python ml/reward_teacher.py --dumps DIR --evals DIR --out FILE.jsonl.gz
Also reports split-half reliability (do fights 0..n/2 and n/2..n pick the same option?).
"""
import argparse, glob, gzip, json, os
import numpy as np

W = {1: {"boss": 0.35, "elite": 0.3, "next": 0.35}, 2: {"boss": 0.35, "elite": 0.3, "next": 0.35}, 3: {"boss": 0.6, "elite": 0.4, "next": 0.0}}


def fight_score(f, max_hp):
    return 1 + 0.5 * f["hp"] / max(1, max_hp) if f["won"] else 0.5 * (1 - f["left"])


def option_scores(r, half=None):
    w = W.get(r["act"], W[3])
    out = []
    for opt in r["results"]:
        by = {}
        for i, f in enumerate(opt):
            by.setdefault(f["grp"], []).append((i, fight_score(f, r["maxHp"])))
        s = 0.0
        for g, xs in by.items():
            if half is not None:
                m = len(xs) // 2
                xs = xs[:m] if half == 0 else xs[m:]
            s += w.get(g, 0) * np.mean([x for _, x in xs])
        out.append(s)
    return np.array(out)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dumps", required=True); ap.add_argument("--evals", required=True); ap.add_argument("--out", required=True)
    a = ap.parse_args()
    dumps = {}
    for p in glob.glob(os.path.join(a.dumps, "*.jsonl")):
        for i, l in enumerate(open(p)):
            dumps[f"{os.path.basename(p)}:{i}"] = l
    evals = []
    for p in glob.glob(os.path.join(a.evals, "*.out")):
        for l in open(p):
            if l.startswith("RERESULT "): evals.append(json.loads(l[9:]))
    agree, skip, n = 0, 0, 0
    gaps = []
    with gzip.open(a.out, "wt") as w:
        for r in evals:
            d = json.loads(dumps[r["key"]])
            sc = option_scores(r)
            best = int(np.argmax(sc))
            h0, h1 = option_scores(r, 0), option_scores(r, 1)
            agree += int(np.argmax(h0) == np.argmax(h1)); n += 1
            skip += int(best == len(sc) - 1)
            gaps.append(float(np.sort(sc)[-1] - np.sort(sc)[-2]) if len(sc) > 1 else 0.0)
            rec = {k: d[k] for k in ["g", "ch", "deck_c", "deck_n", "relics", "potions", "cand_tok", "cand_f", "cand_mask"]}
            rec.update({"run": d["loadout"]["run"], "ret": 0.0, "won": 0, "lp": 0.0, "a": best, "scores": [round(float(x), 4) for x in sc],
                        "floor": d["loadout"]["floor"], "act": r["act"]})
            w.write(json.dumps(rec) + "\n")
    print(json.dumps({"screens": n, "split_half_agreement": round(agree / max(1, n), 3), "teacher_skip_rate": round(skip / max(1, n), 3),
                      "median_gap": round(float(np.median(gaps)), 4)}))


if __name__ == "__main__":
    main()
