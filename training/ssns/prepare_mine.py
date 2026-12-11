"""
Adds your own recordings to the training data, so the model gets good at your mic, your voice and
your room. Put sound files (wav, flac or ogg, any sample rate) in two folders:

    my_recordings/voice/   you (or friends who said OK) talking, in a quiet room, no effects
    my_recordings/noise/   your everyday noises with nobody talking: keyboard, mouse, fan, game sound

    python prepare_mine.py --mine /content/drive/MyDrive/SSNS/my_recordings --data /content/drive/MyDrive/SSNS/data

Run it again after adding files: it replaces what it packed last time.
"""
import argparse
import json
import os
from math import gcd
from pathlib import Path

import numpy as np
import soundfile as sf

SR = 48000
CLIP = 10 * SR  # long recordings are cut into 10-second pieces


def load(path: Path):
    try:
        x, sr = sf.read(str(path), dtype="float32", always_2d=True)
    except Exception as e:
        print(f"  skipped {path.name}: {e}")
        return None
    x = x.mean(1)
    if sr != SR:
        from scipy.signal import resample_poly
        k = gcd(SR, sr)
        x = resample_poly(x, SR // k, sr // k).astype(np.float32)
    peak = np.abs(x).max() if len(x) else 0
    if peak < 1e-4:
        print(f"  skipped {path.name}: silent")
        return None
    return x / max(1.0, peak)


def pack(files, out: Path, kind: str):
    clips, buf, pos = [], [], 0
    for f in files:
        x = load(f)
        if x is None:
            continue
        for s in range(0, len(x), CLIP):
            piece = x[s: s + CLIP]
            if len(piece) < SR:  # under a second: too short to be useful
                continue
            clips.append((pos, len(piece)))
            buf.append(np.round(piece * 32767).astype(np.int16))
            pos += len(piece)
    if not buf:
        return None, 0.0
    name = f"{kind}_000.npy"
    np.save(out / (name + ".tmp.npy"), np.concatenate(buf))
    os.replace(out / (name + ".tmp.npy"), out / name)
    return {"file": name, "source": "mine", "clips": clips}, pos / SR / 60


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--mine", required=True, help="folder with voice/ and noise/ inside")
    ap.add_argument("--data", required=True, help="the packed training data folder (with index.json)")
    a = ap.parse_args()
    mine, data = Path(a.mine), Path(a.data)
    index = json.loads((data / "index.json").read_text())
    exts = {".wav", ".flac", ".ogg"}
    for kind, sub in (("myclean", "voice"), ("mynoise", "noise")):
        files = sorted(p for p in (mine / sub).rglob("*") if p.suffix.lower() in exts) if (mine / sub).exists() else []
        index["shards"].pop(kind, None)
        shard, minutes = pack(files, data, kind) if files else (None, 0.0)
        if shard:
            index["shards"][kind] = [shard]
        print(f"{sub}: {len(files)} files, {minutes:.1f} minutes")
    tmp = data / "index.json.tmp"
    tmp.write_text(json.dumps(index))
    os.replace(tmp, data / "index.json")
    if "myclean" not in index["shards"] and "mynoise" not in index["shards"]:
        print("No recordings found: SSNS-2 will train on the standard data only (that's fine).")


if __name__ == "__main__":
    main()
