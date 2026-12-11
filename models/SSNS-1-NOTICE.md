# SSNS-1 (SoundSocket Noise Suppression, model 1), 48 kHz

`ssns-1.onnx` is SoundSocket's own noise suppression model, made for the Noise suppression pedal.

- Made by: Referee_Kenobi for SoundSocket. Model design, training code and the fake room echoes
  are SoundSocket's own (`training/ssns` on the `ssns-1` branch). Same license as SoundSocket (GPL-3.0).
- Trained on: a slice of Microsoft's Deep Noise Suppression (DNS) Challenge 5 training data
  (48 kHz clean speech and noise), https://github.com/microsoft/DNS-Challenge. Each part of that
  data keeps its own license (listed in that repository's README); the parts used were VCTK and
  LibriVox read speech (clean voice) and Freesound and AudioSet clips (noise).
- Ideas learned from: Sebastian Braun and Ivan Tashev, "Data augmentation and loss normalization
  for deep noise suppression", 2020, https://arxiv.org/abs/2008.06412 (no code used).

Copyright (c) 2026 Referee_Kenobi
