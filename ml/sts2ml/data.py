"""Load featurized decision tensors written by the C# Featurizer (one .npy per tensor)."""
import json
import os

import numpy as np
import torch

LABELS = ["label", "won", "hpfrac", "split", "combat", "step", "lp", "pi", "rstep"]


def load_dir(path: str):
    meta = json.load(open(os.path.join(path, "meta.json")))
    names = [s["name"] for s in meta["spec"]] + [l for l in LABELS if os.path.exists(os.path.join(path, l + ".npy"))]
    arrays = {n: np.load(os.path.join(path, n + ".npy"), mmap_mode="r") for n in names}
    return meta, arrays


def to_tensors(arrays: dict, idx: np.ndarray, device) -> dict:
    out = {}
    for n, a in arrays.items():
        x = np.ascontiguousarray(a[idx])
        t = torch.from_numpy(x)
        out[n] = t.to(device, non_blocking=True)
    return out
