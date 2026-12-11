"""
Makes endless training examples: a random bit of clean voice + a random bit of noise, mixed at a
random loudness, sometimes with a fake room echo. Voice and noise are cut on the CPU; the mixing and
echo happen on the graphics card in batches (Colab only gives 2 CPU cores).
"""
import json
from pathlib import Path

import numpy as np
import torch

SR = 48000
SEG = 4 * SR  # 4-second examples
# Bump when the way examples are mixed changes: check scores from before aren't comparable.
DATA_VERSION = 4  # 4: pretend-mic variety (random mic sound on the voice)


class Clips:
    """All clips of one kind ("clean" or "noise") across the packed files."""

    def __init__(self, folder: Path, kind: str, index: dict, part: str):
        self.arrays, self.items = [], []
        for s in index["shards"].get(kind, []):
            a = np.load(folder / s["file"], mmap_mode="r")
            ai = len(self.arrays)
            self.arrays.append(a)
            self.items += [(ai, start, n) for start, n in s["clips"]]
        if not self.items:
            self.p = None
            return
        # Keep 2% of the clips aside for checking progress (never trained on).
        rng = np.random.default_rng(1234)
        order = rng.permutation(len(self.items))
        cut = max(1, len(order) // 50)
        keep = order[:cut] if part == "val" else order[cut:]
        self.items = [self.items[i] for i in keep]
        lengths = np.array([n for _, _, n in self.items], dtype=np.float64)
        self.p = lengths / lengths.sum()  # longer clips get picked more often

    def get(self, rng: np.random.Generator, loop: bool) -> np.ndarray:
        ai, start, n = self.items[rng.choice(len(self.items), p=self.p)]
        a = self.arrays[ai]
        out = np.zeros(SEG, dtype=np.float32)
        if n >= SEG:
            o = rng.integers(0, n - SEG + 1)
            out[:] = a[start + o: start + o + SEG]
        elif loop:  # noise: repeat it to fill the 4 seconds
            o = rng.integers(0, n)
            clip = np.asarray(a[start: start + n])
            reps = np.tile(clip, SEG // n + 2)
            out[:] = reps[o: o + SEG]
        else:  # voice: put the short clip somewhere in the 4 seconds, silence around it
            o = rng.integers(0, SEG - n + 1)
            out[o: o + n] = a[start: start + n]
        return out / 32768.0


class Examples(torch.utils.data.IterableDataset):
    """
    Endless (voice, noise) pairs. If your own recordings were added (prepare_mine.py), a share of the
    examples (mine_share) uses your voice and/or your noises, so the model gets good at your setup.
    """

    def __init__(self, folder: str, part: str = "train", seed: int = 0, mine_share: float = 0.3):
        super().__init__()
        self.folder = Path(folder)
        index = json.loads((self.folder / "index.json").read_text())
        self.part, self.seed, self.index, self.mine_share = part, seed, index, mine_share
        self.clean = self.noise = None

    def __iter__(self):
        if self.clean is None:  # open the files inside each worker
            self.clean = Clips(self.folder, "clean", self.index, self.part)
            self.noise = Clips(self.folder, "noise", self.index, self.part)
            # Your own recordings are only trained on (the check examples stay the same for everyone).
            mine = self.part == "train" and self.mine_share > 0
            self.my_clean = Clips(self.folder, "myclean", self.index, "train") if mine else None
            self.my_noise = Clips(self.folder, "mynoise", self.index, "train") if mine else None
        info = torch.utils.data.get_worker_info()
        rng = np.random.default_rng([self.seed, info.id if info else 0])
        pick = lambda own, common: own if own is not None and own.p is not None and rng.random() < self.mine_share else common
        while True:
            yield pick(self.my_clean, self.clean).get(rng, loop=False), pick(self.my_noise, self.noise).get(rng, loop=True)


def _fftconv(x: torch.Tensor, h: torch.Tensor) -> torch.Tensor:
    n = x.shape[-1] + h.shape[-1]
    n = 1 << (n - 1).bit_length()
    y = torch.fft.irfft(torch.fft.rfft(x, n) * torch.fft.rfft(h, n), n)
    return y[..., : x.shape[-1]]


def _fake_rooms(b: int, device, g: torch.Generator):
    """
    Our own simple room echo: a click (the direct sound) followed by fading noise (the echoes),
    where the treble fades faster than the bass, like in real rooms. Returns the full echo and
    the 'early' part (first 50 ms) that we still count as the voice.
    """
    r = int(0.6 * SR)
    t = torch.arange(r, device=device) / SR
    t60 = 0.15 + 0.65 * torch.rand(b, 1, device=device, generator=g)  # 0.15 - 0.8 s
    split = 2000 + 4000 * torch.rand(b, 1, device=device, generator=g)  # Hz
    noise = torch.randn(b, r, device=device, generator=g)
    spec = torch.fft.rfft(noise)
    f = torch.fft.rfftfreq(r, 1 / SR).to(device)
    low = torch.fft.irfft(spec * (f < split), r)
    high = torch.fft.irfft(spec * (f >= split), r)
    tail = low * torch.exp(-6.908 * t / t60) + high * torch.exp(-6.908 * t / (0.6 * t60))
    tail[:, :48] = 0  # first echo arrives at least 1 ms after the direct sound
    drr_db = -3 + 18 * torch.rand(b, 1, device=device, generator=g)  # direct vs echo loudness
    tail = tail / tail.pow(2).sum(1, keepdim=True).sqrt() * 10 ** (-drr_db / 20)
    rir = tail
    rir[:, 0] = 1.0
    early = rir.clone()
    early[:, int(0.05 * SR):] = 0
    return rir, early


def _mic_sound(x: torch.Tensor, g: torch.Generator) -> torch.Tensor:
    """
    Gives each voice a random "mic sound", so the model gets used to many kinds of mic, not just
    studio ones: brighter or duller (tilt), more or less bass, sometimes the thin sound of a
    headset (bass cut) or a cheap mic (treble cut). Our own simple EQ, done on the whole clip at once.
    """
    b, n, dev = x.shape[0], x.shape[1], x.device
    u = lambda lo, hi: lo + (hi - lo) * torch.rand(b, 1, device=dev, generator=g)
    yes = lambda p: (torch.rand(b, 1, device=dev, generator=g) < p).float()
    f = torch.fft.rfftfreq(n, 1 / SR).to(dev).clamp(min=10.0)[None]
    db = u(-3, 3) * torch.log2(f / 1000)                                         # tilt per octave
    db = db + u(-6, 6) * torch.sigmoid((u(150, 400) - f) / 60)                   # bass shelf
    db = db - yes(0.3) * 30 * torch.sigmoid((u(80, 250) - f) / 25)               # headset: bass cut
    db = db - yes(0.3) * 40 * torch.sigmoid((f - u(7000, 16000)) / 800)          # cheap mic: treble cut
    db = db * yes(0.7)  # 30% of voices stay as they are
    db = db - db.amax(1, keepdim=True).clamp(min=0)  # never boost anything above where it was
    return torch.fft.irfft(torch.fft.rfft(x) * 10 ** (db / 20), n)


def _rms(x: torch.Tensor) -> torch.Tensor:
    """Loudness of the parts where something is happening (ignores silent stretches)."""
    frames = x[:, : x.shape[1] // 480 * 480].reshape(x.shape[0], -1, 480)
    e = frames.pow(2).mean(-1)
    active = e > e.amax(1, keepdim=True) * 1e-4
    return ((e * active).sum(1) / active.sum(1).clamp(min=1)).sqrt().clamp(min=1e-8)


def mix(clean: torch.Tensor, noise: torch.Tensor, g: torch.Generator):
    """clean, noise: [batch, samples] on the GPU -> (noisy input, voice the model should keep)."""
    b, dev = clean.shape[0], clean.device
    u = lambda lo, hi: lo + (hi - lo) * torch.rand(b, 1, device=dev, generator=g)

    clean = _mic_sound(clean, g)  # the voice as some mic would hear it (also what we want back)

    # Echo on half the examples.
    rir, early = _fake_rooms(b, dev, g)
    echo = torch.rand(b, 1, device=dev, generator=g) < 0.5
    voice_in = torch.where(echo, _fftconv(clean, rir), clean)
    target = torch.where(echo, _fftconv(clean, early), clean)

    # Loudness: voice between -48 and -8 dB (quiet laptop mics up to close, hot headset mics),
    # noise 5 dB louder down to 25 dB quieter than the voice.
    level_db = u(-48, -8)
    gain = 10 ** (level_db / 20) / _rms(voice_in)[:, None]
    voice_in, target = voice_in * gain, target * gain
    snr = u(-5, 25)
    noise = noise * (10 ** ((level_db - snr) / 20)) / _rms(noise)[:, None]

    # Some examples are only noise (so it learns to go fully quiet) or only voice (so it learns
    # to leave clean voice alone).
    pick = torch.rand(b, 1, device=dev, generator=g)
    voice_in = torch.where(pick < 0.08, 0.0, voice_in)
    target = torch.where(pick < 0.08, 0.0, target)
    noise = torch.where(pick > 0.96, noise * 1e-3, noise)

    noisy = voice_in + noise
    peak = noisy.abs().amax(1, keepdim=True)
    squash = torch.where(peak > 0.99, 0.99 / peak, torch.ones_like(peak))
    return noisy * squash, target * squash
