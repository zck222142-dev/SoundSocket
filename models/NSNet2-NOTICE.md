# NSNet2 (Noise Suppression Net 2), 48 kHz

`nsnet2-20ms-48k-baseline.onnx` is Microsoft's NSNet2 noise suppression model, unchanged.

- Made by: Microsoft Corporation, as the baseline model of the Deep Noise Suppression (DNS) Challenge
- Source: https://github.com/microsoft/DNS-Challenge (folder `NSNet2-baseline`, commit before `d1bcd69`)
- License: Creative Commons Attribution 4.0 International (CC BY 4.0), https://creativecommons.org/licenses/by/4.0/
- Paper: Sebastian Braun and Ivan Tashev, "Data augmentation and loss normalization for deep noise
  suppression", 2020, https://arxiv.org/abs/2008.06412

SoundSocket runs this model with its own code (`src/SoundSocket/Dsp/MaskNet.cs` and `AiDenoiser.cs`);
no Microsoft code is included.
