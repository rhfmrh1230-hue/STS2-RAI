"""Load featurized decision tensors written by the C# Featurizer (one .npy per tensor)."""
import json
import os

import numpy as np
import torch

LABELS = ["label", "won", "hpfrac", "split", "combat", "step", "lp", "pi", "rstep"]


class ConcatArray:
    """Row-concatenation of memory-mapped arrays without copying them into RAM (fancy indexing by sorted row ids)."""

    def __init__(self, parts):
        self.parts = parts
        self.offsets = np.cumsum([0] + [len(p) for p in parts])
        self.shape = (int(self.offsets[-1]),) + parts[0].shape[1:]
        self.dtype = parts[0].dtype

    def __len__(self):
        return self.shape[0]

    def __getitem__(self, idx):
        idx = np.asarray(idx)
        out = np.empty((len(idx),) + self.shape[1:], self.dtype)
        part = np.searchsorted(self.offsets, idx, side="right") - 1
        for k in np.unique(part):
            m = part == k
            out[m] = self.parts[k][idx[m] - self.offsets[k]]
        return out

    def __array__(self, dtype=None, copy=None):
        a = np.concatenate([np.asarray(p) for p in self.parts])
        return a.astype(dtype) if dtype is not None else a


def load_dir(path: str):
    """One featurized dir, or several comma-separated dirs with the same tensor spec (combat ids are offset per dir)."""
    if "," in path:
        metas, arrs = zip(*[load_dir(p) for p in path.split(",")])
        names = [n for n in arrs[0] if all(n in a for a in arrs)]
        out = {}
        for n in names:
            parts = list(a[n] for a in arrs)
            if n == "combat":
                off, adj = 0, []
                for a in parts:
                    adj.append(np.asarray(a) + off); off += int(np.asarray(a).max()) + 1
                parts = adj
            out[n] = ConcatArray(parts)
        meta = dict(metas[0]); meta["samples"] = sum(m["samples"] for m in metas)
        return meta, out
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
