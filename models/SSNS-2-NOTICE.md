# SSNS-2 (SoundSocket Noise Suppression, model 2), 48 kHz

`ssns-2.onnx` is SoundSocket's second own noise suppression model, made for the Noise suppression pedal.
It started from SSNS-1 and was trained further to keep more of the voice: cutting voice costs more
than leaving a little noise (extra in the lower voice, 500-1500 Hz), and every training voice got a
random "mic sound" so it handles many kinds of mic.

- Made by: Referee_Kenobi for SoundSocket. Model design, training code, the fake room echoes and the
  pretend-mic sounds are SoundSocket's own (`training/ssns` on the `ssns-1` branch). Same license as
  SoundSocket (GPL-3.0).
- Trained on: the same slice of Microsoft's Deep Noise Suppression (DNS) Challenge 5 training data as
  SSNS-1 (48 kHz VCTK and LibriVox read speech, Freesound and AudioSet noise),
  https://github.com/microsoft/DNS-Challenge. Each part keeps its own license (listed in that
  repository's README).
- Ideas learned from: Sebastian Braun and Ivan Tashev, "Data augmentation and loss normalization
  for deep noise suppression", 2020, https://arxiv.org/abs/2008.06412 (no code used).

Copyright (c) 2026 Referee_Kenobi
