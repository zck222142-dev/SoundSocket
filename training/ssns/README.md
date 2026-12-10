# SSNS-1 — SoundSocket Noise Suppression, model 1

Our own AI noise remover for the Noise suppression pedal (the "Socket.AI" project). It sits next to
Basic and NSNet2 in the pedal's engine list.

## How to train

Open `SSNS-1_training.ipynb` in Google Colab (free is fine) and run the cells top to bottom.
Progress is saved to Google Drive, so a cut-off session just carries on next time.

Direct link: https://colab.research.google.com/github/zck222142-dev/soundsocket/blob/ssns-1/training/ssns/SSNS-1_training.ipynb

## What's in here

| File | What it does |
|---|---|
| `features.py` | Turns sound into 513 frequency bands exactly like the app (`AiDenoiser.cs`) |
| `model.py` | The SSNS-1 model, and saving it as an ONNX file the app can load |
| `prepare_data.py` | Downloads a slice of Microsoft's 48 kHz DNS Challenge data and packs it |
| `data.py` | Mixes voice + noise (+ fake room echo) into endless training examples |
| `train.py` | Training, with save/resume for free Colab |
| `denoise.py` | Cleans a sound file with SSNS-1 or NSNet2, for listening tests |

## The model

    513 bands -> Dense 384 -> ReLU -> GRU 384 -> GRU 384 -> Dense 384 -> ReLU -> Dense 513 -> Sigmoid

About 2.3 million numbers (NSNet2 has about 6.3 million), so it uses less CPU. It only uses layers
that SoundSocket's own model player (`MaskNet.cs`) runs. The exported file was checked against
`MaskNet.cs`: same output as PyTorch to within 0.0000001.

## Training data

Microsoft's Deep Noise Suppression (DNS) Challenge 5 data, https://github.com/microsoft/DNS-Challenge.
Each part keeps its own license (listed in that repo's README); credit goes in the model's NOTICE file
when it ships. The room echoes are made by our own code.
