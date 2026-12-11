# SoundSocket

**Send any sound anywhere on your PC.** SoundSocket takes audio from any input (a mic, everything playing on your speakers, or a single app) and sends it to any output. Between them you can plug in effect pedals like a guitar rig: noise removal (including AI), gate, EQ, compressor, voice changer, echo canceller and more.

It's a free alternative to Voicemeeter for Windows and Linux, built on each system's own audio. It has a soundboard, instant replay, scenes, hotkeys and MIDI controller support.

**Version 1.4** · Free and open source (GPL-3.0)

## Install

Download the installer for your system from the [Releases page](https://github.com/zck222142-dev/SoundSocket/releases/latest):

| System | Download | Then |
|---|---|---|
| **Windows 10 / 11** | `SoundSocket-Setup.exe` | Double-click it and press **Install**. |
| **Windows 10, 32-bit** (older PCs) | `SoundSocket-Setup-32bit.exe` | Same as above. Opens in the **Simple view**. |
| **Linux** (Ubuntu, Mint, Pop!_OS, Debian…) | `SoundSocket-linux-x64.deb` | Double-click it and press **Install** in the Software app. |
| Other Linux | `SoundSocket-linux-x64.tar.gz` | Unpack anywhere and run `SoundSocket`. |

After that, SoundSocket is in your Start menu / apps menu like any other app.

- **Windows:** it installs just for you (no admin prompt) and shows up in **Settings → Apps → Installed apps**, where you can uninstall it. Windows may show a blue "Windows protected your PC" box because the installer isn't code-signed. Click **More info → Run anyway**.
- **Linux:** remove it like any other app from the Software app, or with `sudo apt remove soundsocket`.

**Updating:** when a new version is out, an **Update** button appears in the top bar. Press it. SoundSocket downloads the update, closes, installs it and opens again. On Linux you'll be asked for your password once.

## Quick start

The first time you open SoundSocket, a **setup wizard** asks for your mic and headphones, and whether you want Discord, mic clean-up, a soundboard and to hear yourself. Then it builds the board for you. You can run it again from **Settings → Share & setup**.

**Simple or Full:** the switch in the top bar picks how you see your setup.
- **Simple** shows **channels in rows**, like tracks in Audacity: what comes in → the pedals it goes through → where it goes out. Add a channel, pick the devices, add pedals with **+ pedal**, move them with ◀ ▶, click one to adjust it. It has the everyday pedals: noise gate, noise suppression, EQ, compressor, limiter, delay and stereo tools.
- **Full** is the node board with every pedal, splits, mixes and the rest. Both show the same setup, so you can switch any time. (The 32-bit version has the Simple view only.)

To build a board by hand in Full view:

1. Click a source on the left (for example **Mic / Input**) and a destination (for example **Output**).
2. Pick the device in each node's dropdown.
3. Drag a wire from the teal dot on the source to the destination.
4. Add effects by dropping pedals between them: source → pedal → pedal → destination. Turn the knobs right on the pedal, click **Edit** for every setting, and press the footswitch to bypass it. Click a wire to change its volume.

Closing the window doesn't stop the audio. Open SoundSocket again to bring the window back, or use **Settings → Quit** to stop it completely. The window is a page that SoundSocket serves only on your own PC (`http://127.0.0.1:8417`); other computers can't reach it.

## Features

### Sources and destinations

- **Mic / Input**: microphones and line-ins.
- **Speaker capture**: everything playing on an output.
- **App audio**: just one app's sound (Windows 11 or Linux).
- **💬 Discord**: your friends' voices, on their own.
- **🎹 Soundboard**: sound files (MP3, WAV, OGG…, up to about 2½ minutes each) played with pads or hotkeys.
- **Output**: speakers or headphones.
- **🔌 Virtual mic**: Discord or any app hears SoundSocket as a mic.
  - Windows: uses **VB-Cable**, which SoundSocket installs for you. Discord picks **"CABLE Output"** as its mic.
  - Linux: Discord picks **"SoundSocket Discord Mic"**.
- **● Recorder**: wire things in and press **Record** to save `.wav` files. Changing wires while recording keeps the take in one file.
- **⏪ Instant replay**: always keeps the last 15 seconds to 5 minutes of what's wired in (in memory only). Press **Save replay** or its hotkey to save it. Press **✂ Edit & play out** to trim it, set its volume and fades, then play it out of the node's own socket (to Discord, your headphones…), save it as a file, or turn it into a soundboard button.

One source can go to many places, and many sources can mix into one.

### Effect pedals

Each pedal is its own node with a wire in, a wire out and a footswitch. Chain them, for example `Mic → Noise suppression → Gate → EQ → Compressor → Discord`.

| Pedal | What it does |
|---|---|
| 🧹 Noise suppression | Removes background noise. Pick the engine in **Edit**: **Basic** (fans, hiss, hum), **NSNet2** (AI by Microsoft, also removes keyboards, clicks and barking) or our own AI models: **SSNS-2** (keeps more of your voice than NSNet2, removes about as much noise) and **SSNS-1** (removes the most noise, can sound thinner). |
| 🧽 Echo canceller | Stops friends hearing themselves when you use speakers. Wire your mic into the top socket and what goes to your speakers into the pink one. |
| 🚪 Noise gate | Silences quiet noise between words. |
| 🎚 Equalizer | Shape the tone: 6 bands plus low cut. |
| 🗜 Compressor | Evens out the volume. |
| 🧱 Limiter | Nothing gets louder than the ceiling. |
| 🦆 Ducker | Music or game audio gets quieter while you talk (your mic goes into its pink socket). |
| 🐍 De-esser | Tames harsh "sss" sounds. |
| 📏 Auto-gain | Keeps your volume steady without boosting silence. |
| 🎭 Voice changer | Pitch up or down, plus robot voice (presets: Deep, Chipmunk, Robot, Monster). |
| 🔥 Distortion | Overdrive, fuzz, bitcrusher, radio/walkie-talkie. |
| 🌀 Chorus / Flanger / Phaser | The classic swirly guitar-pedal sounds. |
| 🔁 Delay / Echo | Echoes, or a plain delay to line audio up with video. |
| 🏛 Reverb | Room, hall or bathroom sound. |
| ↔️ Stereo tools | Mono, left or right only (fixes one-sided mics), swap, pan, width. |
| 🎚 Gain / Mixer | A volume knob; wire several sources in to mix them. |
| 🔀 Switch | A hotkey cuts the sound and brings it back. Modes: toggle, **push-to-talk**, **push-to-mute**, and **flip/flop** (two outputs; each press swaps the sound between them, e.g. headphones ↔ speakers). |
| 🎛 Slider | A 0–100% fader with hotkeys for up, down and silent/back. |
| 📊 Spectrum analyzer | A live picture of your sound's frequencies. |

**Expert mode** (tick it in the pedal's **Edit** panel) gives the Equalizer, Compressor and Noise gate in-depth controls:

- **Equalizer**: a full-window editor with a live picture of your sound before and after. Up to 24 bands: cuts (6–48 dB/oct), shelves, bells, notches and band passes. Each band can change only left, right, mid or side, be **dynamic** (acts only when that range gets loud), or be soloed.
- **Compressor**: soft knee, peak or RMS, ignore bass, lookahead, parallel mix, auto makeup and a live graph.
- **Noise gate**: hysteresis, listen only above/below a frequency, lookahead and a live open/closed meter.

### Control

- **Hotkeys** for almost everything: record, mute a node or wire, bypass a pedal, push-to-talk, scenes, soundboard sounds, instant replay, mute all and more. On Windows they work everywhere, even in games.
- **🎛 MIDI controllers**: in Settings, turn on **Use a MIDI controller**, press **+ Add a knob or button**, move a knob or press a pad, then pick what it does. Knobs set volumes; pads do any hotkey action.
- **Scenes**: save every volume, mute, bypass, Switch and Slider as a scene (Gaming, Streaming, Quiet…) and switch from the top bar or with a hotkey.
- **🔇 Mute all**: one button or hotkey silences every output. Recorders keep recording.
- **Undo / redo**: ↶ ↷ in the top bar, or Ctrl+Z / Ctrl+Y.
- **Tray icon** (Windows): double-click to open; right-click for Mute all, Restart engine and Quit.
- **Start with your computer** (optional), quietly in the background.

### Canvas

- **Big canvas**: drag the background to move around, scroll to zoom, ⤢ to fit everything.
- **🖌 Paint**: color pedals and wires with a brush.
- **📝 Notes** and **▭ Group boxes** to label and organise your board.
- **Snapping** to a grid (Settings → Canvas).
- **Tidy wires**: double-click a wire to add a bend dot and drag it. Drop dots onto each other to bundle wires into one thick bus (with a count). Double-click a dot to remove it.
- **Keybind pop-ups** (Windows): Settings → Hotkeys can show a short pop-up at the bottom of the screen whenever a keybind or MIDI button does something, so you know it worked while SoundSocket is in the background.
- **Edit in the middle**: Settings → Canvas can open Edit and Settings as a window in the middle of the screen instead of on the right.

### Sharing and more

- **Share setups**: Settings → Share & setup exports your board to a `.soundsocket` file and imports a friend's. Devices are matched by name. Soundboard sound files aren't included.
- **Hear yourself**: monitor any source in your headphones with one button.
- **Auto restart**: the audio engine restarts by itself when a device is unplugged or plugged back in (there's also a button and a hotkey).
- **Custom virtual devices** (Linux): make new "SoundSocket" outputs and mics that other apps can pick.

## Good to know

- **App audio and the Discord source** need Windows 11 on Windows (Windows 10 doesn't have Microsoft's per-app capture). On Windows 10, set the app's output to a VB-Cable and add that cable as a **Mic / Input** node.
- The AI engines (**NSNet2**, **SSNS-1**, **SSNS-2**) add about 30 ms of delay and use more processor than Basic (the SSNS models about a third of NSNet2's). Don't stack it with Discord's own noise suppression (Krisp): use one or the other.
- **Hotkeys on Linux** only work while the SoundSocket window is focused, because Linux doesn't let apps grab keys system-wide. For keys that work everywhere, add a shortcut in your desktop's keyboard settings that runs `/path/to/SoundSocket --action record` (or `restart`, `mute <id>`, …).
- **Mac** isn't supported.

### Something wrong?

Go to **Settings → About → Open log folder** and send `soundsocket.log` along with what happened (for example: the window went blank, the sound stopped, or SoundSocket closed). Crashes are written there.

## VB-Cable (Windows)

On Windows, SoundSocket uses **VB-Cable**, a virtual audio cable made by VB-Audio ([vb-cable.com](https://vb-cable.com)), so Discord and other apps can hear it as a mic. It's included unchanged, as [VB-Audio's licensing](https://vb-audio.com/Services/licensing.htm) allows, and installed with their own setup:

- New installs: `SoundSocket-Setup.exe` installs it (the box is ticked by default).
- Already have SoundSocket: **Settings → VB-Cable → Install VB-Cable**.

Restart your PC afterwards. Then add the **🔌 CABLE Input** node, wire your chain into it, and pick **"CABLE Output"** as your mic in Discord.

**VB-CABLE is a donationware, all participations are welcome.** If it's useful to you, consider supporting VB-Audio at [vb-cable.com](https://vb-cable.com). One cable is free; more cost about $15 once from VB-Audio.

To remove VB-Cable, run VB-Audio's setup again and choose to remove the driver (or remove it in Device Manager). Uninstalling SoundSocket leaves VB-Cable in place, in case other apps use it.

**Backup option:** if VB-Cable doesn't work for you, switch on **Settings → Mic plug-in (backup)**. It adds a small SoundSocket add-on to your real mic, so Discord hears SoundSocket through that mic. Remove it there before uninstalling SoundSocket.

## Building from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download).

```
dotnet build SoundSocket.sln
dotnet test SoundSocket.sln
dotnet run --project src/SoundSocket
```

On Linux you also need `libpulse` and `pactl`. Almost every desktop distro already has them, including PipeWire-based ones.

### Making a release

Change `<Version>` in `src/SoundSocket/SoundSocket.csproj` and `src/SoundSocket.Setup/SoundSocket.Setup.csproj` (for example to `1.1.0`) and push to `main`. GitHub Actions builds the Windows installer, the Linux .deb and the update files, and publishes the release as `v1.1.0` in about 5 minutes. After that, everyone's Update button offers it. Other branches get beta releases (`v1.1.0-beta.N`).

### How it's made

- C# / .NET 8, using only Microsoft's own libraries.
- Windows audio: WASAPI (Windows' own audio system), with our own code to talk to it. App capture uses Windows' process loopback feature (Windows 11).
- Linux audio: the PulseAudio API, which PipeWire also provides.
- Effects are written from the math. For example, the EQ filters follow the well-known "Audio EQ Cookbook" formulas.
- AI noise removal: our own small model player reads the ONNX model file and runs it with SIMD maths. Its results are checked against Microsoft's ONNX Runtime in the tests.
- The window is plain HTML/CSS/JavaScript with no outside libraries.

Settings live in `%APPDATA%\SoundSocket` (Windows) or `~/.config/soundsocket` (Linux), along with the log file.

## History

How SoundSocket grew, release by release. Each purple loop is a beta that was tested and then merged in.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/release-history-dark.svg">
  <img alt="SoundSocket release history: from v0.1.0 to the latest version, with each beta branch merging back in" src="docs/release-history-light.svg" width="680">
</picture>

## Licence and credits

SoundSocket is Copyright (c) 2026 Referee_Kenobi, released under the [GNU General Public License v3.0](LICENSE). You may use, share and change it; if you share a changed version, it must stay under the GPL with its source available. See [COPYRIGHT.md](COPYRIGHT.md).

Made with the help of others' work:

- **NSNet2** noise suppression model by **Microsoft** (DNS Challenge), used unchanged under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). See [models/NSNet2-NOTICE.md](models/NSNet2-NOTICE.md).
- **SSNS-1** noise suppression model: SoundSocket's own, trained on Microsoft's DNS Challenge data. See [models/SSNS-1-NOTICE.md](models/SSNS-1-NOTICE.md).
- **SSNS-2** noise suppression model: SoundSocket's own, built on SSNS-1 with the same data. See [models/SSNS-2-NOTICE.md](models/SSNS-2-NOTICE.md).
- **VB-Cable** by **VB-Audio Software** ([vb-cable.com](https://vb-cable.com)), donationware, included as VB-Audio allows.
- **.NET** by **Microsoft**, MIT License.
