"""
Downloads a slice of Microsoft's DNS Challenge 5 training data (48 kHz) and packs it into a few big
files that are quick to copy into Colab each session.

Output folder:
    clean_000.npy, clean_001.npy, ...   voice, 16-bit, 48 kHz, one long array per file
    noise_000.npy, ...                  noise, same format
    index.json                          where each clip starts and ends

Run:  python prepare_data.py --out /content/drive/MyDrive/SSNS/data
It picks up where it left off if Colab cuts the session.

The data is Microsoft's (DNS Challenge, https://github.com/microsoft/DNS-Challenge). Each part keeps
its own license (see that repo's README); we only download it and repack it, no code of theirs is used.
"""
import argparse
import json
import os
import shutil
import subprocess
from pathlib import Path

import numpy as np
import soundfile as sf

AZURE = "https://dnschallengepublic.blob.core.windows.net/dns5archive/V5_training_dataset"

# (kind, archive, how much of it to download, hours of audio to keep)
# Archives are read from the start and cut off at the limit; whatever was fully unpacked is used.
SOURCES = [
    ("clean", "Track1_Headset/vctk_wav48_silence_trimmed.tgz.partaa", 4.0e9, 7.0),
    ("clean", "Track1_Headset/read_speech.tgz.partaa", 3.0e9, 5.0),
    ("noise", "noise_fullband/datasets_fullband.noise_fullband.freesound_000.tar.bz2", 2.5e9, 4.0),
    ("noise", "noise_fullband/datasets_fullband.noise_fullband.audioset_000.tar.bz2", 2.5e9, 4.0),
]

SR = 48000
SHARD_SAMPLES = 1_000_000_000 // 2  # about 1 GB per file
MIN_SECONDS = 1.0


def full_band(x: np.ndarray) -> bool:
    """
    True if the clip really has sound above 10 kHz. Some clips are old low-quality recordings that
    were only converted to 48 kHz. Training on those would teach the model to cut the treble.
    """
    n = 4096
    if len(x) < n * 4:
        return False
    frames = x[: len(x) // n * n].reshape(-1, n)
    loud = frames[np.argsort((frames ** 2).mean(1))[-max(4, len(frames) // 4):]]  # loudest quarter
    spec = (np.abs(np.fft.rfft(loud * np.hanning(n), axis=1)) ** 2).mean(0)
    top = spec[int(10000 / SR * n): int(20000 / SR * n)].sum()
    return top / (spec.sum() + 1e-20) > 1e-5


def read_mono(path: Path):
    try:
        x, sr = sf.read(str(path), dtype="float32", always_2d=True)
    except Exception:
        return None
    if sr != SR or len(x) < MIN_SECONDS * SR:
        return None
    x = x.mean(1)
    peak = np.abs(x).max()
    if peak < 1e-4:
        return None
    if peak > 1:
        x = x / peak
    return x


class Packer:
    def __init__(self, out: Path, kind: str, index: dict, source: str):
        self.out, self.kind, self.index, self.source = out, kind, index, source
        self.buf, self.clips, self.size = [], [], 0

    def add(self, x: np.ndarray):
        self.clips.append((self.size, len(x)))
        self.buf.append(np.round(x * 32767).astype(np.int16))
        self.size += len(x)
        if self.size >= SHARD_SAMPLES:
            self.flush()

    def flush(self):
        if not self.buf:
            return
        taken = {s["file"] for k in self.index["shards"].values() for s in k}
        n = 0
        while f"{self.kind}_{n:03d}.npy" in taken:
            n += 1
        name = f"{self.kind}_{n:03d}.npy"
        np.save(self.out / (name + ".tmp.npy"), np.concatenate(self.buf))
        os.replace(self.out / (name + ".tmp.npy"), self.out / name)
        self.index["shards"].setdefault(self.kind, []).append({"file": name, "source": self.source, "clips": self.clips})
        self.buf, self.clips, self.size = [], [], 0
        save_index(self.out, self.index)


def save_index(out: Path, index: dict):
    tmp = out / "index.json.tmp"
    tmp.write_text(json.dumps(index))
    os.replace(tmp, out / "index.json")


def download(archive: str, limit: float, dest: Path):
    dest.mkdir(parents=True, exist_ok=True)
    flag = "-j" if archive.endswith(".bz2") else "-z"
    # Read the start of the archive only. tar complains when the stream is cut off; that's expected.
    cmd = (f'curl -sL --retry 5 "{AZURE}/{archive}" | head -c {int(limit)} '
           f'| tar -x {flag} -C "{dest}" --ignore-zeros 2>/dev/null; true')
    subprocess.run(cmd, shell=True, check=False)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True, help="folder for the packed data (e.g. on Google Drive)")
    ap.add_argument("--tmp", default="/content/ssns_download", help="scratch folder on the local disk")
    args = ap.parse_args()
    out, tmp = Path(args.out), Path(args.tmp)
    out.mkdir(parents=True, exist_ok=True)
    idx_path = out / "index.json"
    index = json.loads(idx_path.read_text()) if idx_path.exists() else {"sr": SR, "shards": {}, "done": []}

    for kind, archive, limit, hours in SOURCES:
        if archive in index["done"]:
            print(f"already have {archive}")
            continue
        # A session that was cut off part way: forget what it packed from this archive and redo it.
        for k in index["shards"]:
            index["shards"][k] = [s for s in index["shards"][k] if s.get("source") != archive]
        print(f"downloading the first {limit / 1e9:.1f} GB of {archive} ...", flush=True)
        shutil.rmtree(tmp, ignore_errors=True)
        download(archive, limit, tmp)
        files = sorted(p for p in tmp.rglob("*") if p.suffix.lower() in (".wav", ".flac"))
        rng = np.random.default_rng(len(index["done"]))
        rng.shuffle(files)
        packer = Packer(out, kind, index, archive)
        kept = skipped = 0
        budget = hours * 3600 * SR
        for p in files:
            x = read_mono(p)
            if x is None or (kind == "clean" and not full_band(x)):
                skipped += 1
                continue
            packer.add(x)
            kept += len(x)
            if kept >= budget:
                break
        packer.flush()
        index["done"].append(archive)
        save_index(out, index)
        print(f"  kept {kept / SR / 3600:.1f} h from {len(files)} files ({skipped} skipped)", flush=True)
    shutil.rmtree(tmp, ignore_errors=True)
    for kind in ("clean", "noise"):
        n = sum(len(s["clips"]) for s in index["shards"].get(kind, []))
        print(f"{kind}: {n} clips")


if __name__ == "__main__":
    main()
