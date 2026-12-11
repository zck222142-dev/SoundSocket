"""
Cleans a sound file with SSNS-1 (and optionally NSNet2, to compare), the same way the app does.

    python denoise.py input.wav --model run1/best.pt --out cleaned.wav
    python denoise.py input.wav --onnx ../../models/nsnet2-20ms-48k-baseline.onnx --out nsnet2.wav
"""
import argparse
from math import gcd

import numpy as np
import soundfile as sf
import torch

from features import SR, features, istft, stft
from model import SSNS


def load_48k(path: str) -> np.ndarray:
    x, sr = sf.read(path, dtype="float32", always_2d=True)
    x = x.mean(1)  # like the app: the mix of left and right
    if sr != SR:
        from scipy.signal import resample_poly
        k = gcd(SR, sr)
        x = resample_poly(x, SR // k, sr // k).astype(np.float32)
    return x


def clean(x: np.ndarray, gains_fn, max_reduction_db: float = -40.0) -> np.ndarray:
    floor = 10 ** (max_reduction_db / 20)
    spec = stft(torch.from_numpy(x)[None])
    with torch.no_grad():
        g = gains_fn(features(spec)).clamp(floor, 1.0)
    return istft(spec * g)[0].numpy()


def torch_gains(model_path: str):
    sd = torch.load(model_path, map_location="cpu")
    if "model" in sd:  # a full checkpoint
        sd = sd["model"]
    m = SSNS(sd["inp.weight"].shape[0])
    m.load_state_dict(sd)
    m.eval()
    return m


def onnx_gains(path: str):
    import onnxruntime as ort  # Microsoft's ONNX Runtime, only used here for comparing
    s = ort.InferenceSession(path)
    name = s.get_inputs()[0].name
    return lambda f: torch.from_numpy(s.run(None, {name: f.numpy().astype(np.float32)})[0])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("input")
    ap.add_argument("--model", help="SSNS checkpoint (best.pt or checkpoint.pt)")
    ap.add_argument("--onnx", help="an ONNX model file instead (e.g. NSNet2 or an exported SSNS-1)")
    ap.add_argument("--out", required=True)
    ap.add_argument("--max-reduction", type=float, default=-40.0, help="dB, like the pedal's setting")
    a = ap.parse_args()
    fn = onnx_gains(a.onnx) if a.onnx else torch_gains(a.model)
    y = clean(load_48k(a.input), fn, a.max_reduction)
    sf.write(a.out, y, SR)
    print(f"wrote {a.out}")


if __name__ == "__main__":
    main()
