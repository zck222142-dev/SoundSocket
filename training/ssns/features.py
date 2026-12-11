"""
Sound <-> frequency bands, done exactly the way SoundSocket's AiDenoiser.cs does it, so the model
learns on the same numbers it will see in the app.

- 48 kHz audio
- 20 ms windows (960 samples), a new one every 10 ms (480 samples)
- square-root Hann window (periodic), used on the way in and on the way out
- window padded with zeros to 1024 samples, then FFT -> 513 frequency bands
- the model's input: log10 of the power in each band (never below 1e-12)
"""
import math

import torch

SR = 48000
WIN = 960
HOP = 480
NFFT = 1024
BINS = NFFT // 2 + 1  # 513


def window(device=None) -> torch.Tensor:
    n = torch.arange(WIN, dtype=torch.float32, device=device)
    return torch.sqrt(0.5 - 0.5 * torch.cos(2 * math.pi * n / WIN))


def stft(x: torch.Tensor) -> torch.Tensor:
    """x: [batch, samples] -> complex [batch, frames, 513]. Same framing as the app."""
    frames = x.unfold(-1, WIN, HOP) * window(x.device)
    return torch.fft.rfft(frames, n=NFFT)


def istft(spec: torch.Tensor) -> torch.Tensor:
    """complex [batch, frames, 513] -> [batch, samples]. Overlap-add like the app."""
    frames = torch.fft.irfft(spec, n=NFFT)[..., :WIN] * window(spec.device)
    b, f, _ = frames.shape
    out = torch.nn.functional.fold(
        frames.transpose(1, 2), output_size=(1, (f - 1) * HOP + WIN),
        kernel_size=(1, WIN), stride=(1, HOP))
    return out.reshape(b, -1)


def features(spec: torch.Tensor) -> torch.Tensor:
    """The model's input: log10 power per band, exactly like AiDenoiser.cs."""
    power = spec.real ** 2 + spec.imag ** 2
    return torch.log10(torch.clamp(power, min=1e-12))
