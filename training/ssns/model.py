"""
SSNS-1: SoundSocket Noise Suppression, model 1.

Our own design. It only uses the layer types SoundSocket's own model player (MaskNet.cs) runs:
dense layers, one-way GRU memory layers, ReLU and Sigmoid. One frame of 513 band loudnesses goes in,
513 gains (0 = noise, turn it off; 1 = voice, keep it) come out, 100 times a second.

    513 bands -> Dense -> ReLU -> GRU -> GRU -> Dense -> ReLU -> Dense -> Sigmoid -> 513 gains
"""
import torch
from torch import nn

from features import BINS


class SSNS(nn.Module):
    def __init__(self, hidden: int = 384):
        super().__init__()
        self.hidden = hidden
        # Typical loudness per band, worked out from the training data before training starts.
        # Folded into the first layer when the model is exported, so the app never needs it.
        self.register_buffer("mean", torch.zeros(BINS))
        self.register_buffer("std", torch.ones(BINS))
        self.inp = nn.Linear(BINS, hidden)
        self.gru1 = nn.GRU(hidden, hidden, batch_first=True)
        self.gru2 = nn.GRU(hidden, hidden, batch_first=True)
        self.mid = nn.Linear(hidden, hidden)
        self.out = nn.Linear(hidden, BINS)

    def forward(self, feat: torch.Tensor) -> torch.Tensor:
        """feat: [batch, frames, 513] log10 power -> gains [batch, frames, 513]."""
        x = (feat - self.mean) / self.std
        return self.body(x)

    def body(self, x: torch.Tensor) -> torch.Tensor:
        x = torch.relu(self.inp(x))
        x, _ = self.gru1(x)
        x, _ = self.gru2(x)
        x = torch.relu(self.mid(x))
        return torch.sigmoid(self.out(x))

    def parameters_count(self) -> int:
        return sum(p.numel() for p in self.parameters())


class _ForExport(nn.Module):
    """The same model with the loudness normalisation folded into the first layer."""

    def __init__(self, m: SSNS):
        super().__init__()
        import copy
        self.m = copy.deepcopy(m).float().cpu().eval()
        with torch.no_grad():
            w, b = self.m.inp.weight, self.m.inp.bias  # w: [hidden, 513]
            # inp((x - mean) / std) == (w / std) x + (b - w (mean / std))
            new_b = b - w @ (self.m.mean / self.m.std)
            w.div_(self.m.std)
            b.copy_(new_b)

    def forward(self, feat):
        return self.m.body(feat)


def export_onnx(m: SSNS, path: str) -> None:
    """Save the model as an ONNX file SoundSocket can load."""
    net = _ForExport(m)
    dummy = torch.zeros(1, 4, BINS)
    torch.onnx.export(
        net, (dummy,), path,
        input_names=["features"], output_names=["gains"],
        dynamic_axes={"features": {1: "frames"}, "gains": {1: "frames"}},
        opset_version=14, dynamo=False)
    _tidy(path)


def _tidy(path: str) -> None:
    """
    PyTorch adds bookkeeping that SoundSocket's player doesn't need: it builds an all-zero starting
    memory for each GRU (zero is already the default) and leaves a few unused leftovers. Take those
    out so every remaining layer sits on one straight path from input to output.
    """
    import onnx
    model = onnx.load(path)
    g = model.graph
    for n in g.node:
        if n.op_type == "GRU" and len(n.input) > 5:
            n.input[5] = ""  # initial memory: leave empty = zeros
            while n.input and n.input[-1] == "":
                n.input.pop()
    while True:  # drop nodes whose results nobody uses
        used = {i for n in g.node for i in n.input} | {o.name for o in g.output}
        dead = [n for n in g.node if not any(o in used for o in n.output)]
        if not dead:
            break
        for n in dead:
            g.node.remove(n)
    used = {i for n in g.node for i in n.input}
    for t in [t for t in g.initializer if t.name not in used]:
        g.initializer.remove(t)
    onnx.checker.check_model(model)
    onnx.save(model, path)
