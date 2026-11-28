"""Export a trained Net to ONNX for the C# simulator (ONNX Runtime).

usage: .venv/bin/python ml/export_onnx.py MODEL_PT VOCAB_JSON SAMPLE_DATA_DIR OUT_ONNX
"""
import sys

import numpy as np
import torch

from sts2ml.data import load_dir, to_tensors
from sts2ml.model import INPUTS, Net, load_compatible, load_vocab


class Wrapper(torch.nn.Module):
    def __init__(self, net):
        super().__init__()
        self.net = net

    def forward(self, *args):
        logits, win, hp, ret = self.net(dict(zip(INPUTS, args)))
        return logits, torch.sigmoid(win), torch.sigmoid(hp), ret


def main(model_pt, vocab, data_dir, out):
    sd = torch.load(model_pt, map_location="cpu")
    if any(k.startswith("tf.") for k in sd):  # transformer variant (sts2ml/model_tf.py)
        from sts2ml.model_tf import TfNet
        net = TfNet(load_vocab(vocab))
    else:
        net = Net(load_vocab(vocab))
    skipped = load_compatible(net, torch.load(model_pt, map_location="cpu"))
    if skipped:
        print("note: freshly initialised (shape changed):", skipped)
    net.eval()
    _, arrays = load_dir(data_dir)
    b = to_tensors(arrays, np.arange(2), "cpu")
    args = tuple(b[n] for n in INPUTS)
    wrapper = Wrapper(net).eval()
    torch.onnx.export(wrapper, args, out, input_names=INPUTS, output_names=["logits", "win", "hp", "ret"],
                      dynamic_axes={n: {0: "batch"} for n in INPUTS + ["logits", "win", "hp", "ret"]}, opset_version=17, dynamo=False)
    # parity check
    import onnxruntime as ort
    sess = ort.InferenceSession(out, providers=["CPUExecutionProvider"])
    o = sess.run(None, {n: b[n].numpy() for n in INPUTS})
    wrapper.eval()  # export restores the module's prior mode
    with torch.no_grad():
        t = wrapper(*args)
    print("exported", out, "max |diff| logits", float(np.abs(o[0] - t[0].numpy()).max()), "win", float(np.abs(o[1] - t[1].numpy()).max()))


if __name__ == "__main__":
    main(*sys.argv[1:])
