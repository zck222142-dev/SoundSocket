# SoundSocket

Send any audio anywhere on your PC. SoundSocket takes sound from any input (a mic, everything playing on a speaker, or a single app) and sends it to any output, with 18 effect pedals (noise suppression, gate, EQ, compressor, reverb, voice changer, distortion and more) you plug in between them like a guitar rig.

It's a free, simple alternative to Voicemeeter, built only on Windows/Linux's own audio systems. You don't need to install any drivers.

## Features

- **Node graph routing**: drag wires from sources to destinations. One source can go to many outputs, and many sources can mix into one.
- **Setup wizard**: the first time you open SoundSocket it asks for your mic and headphones, and whether you want Discord, mic clean-up, a soundboard and to hear yourself, then builds the board. Run it again from Settings → Share & setup.
- **Sources**: microphones and line-ins, **speaker capture** (everything playing on an output), **app audio** (just one app), and a **💬 Discord** source for your friends' voices.
- **🎹 Soundboard**: add sound files (MP3, WAV, OGG…, up to about 2½ minutes each) and play them with pads or hotkeys. Wire it into the virtual mic so Discord hears it, and into your headphones so you do too.
- **🔌 Virtual mic** (shows as **"CABLE Input (VB-Audio Virtual Cable)"** when VB-Cable is installed): Discord or any app hears SoundSocket as a mic.
  - Windows: uses **VB-Cable**, which SoundSocket installs for you. Discord picks **"CABLE Output"** as its mic. Backup option: the SoundSocket mic plug-in (switch it on in Settings).
  - Linux: Discord picks **"SoundSocket Discord Mic"**.
- **Effect pedals**: each one is its own node with a wire in, a wire out and a footswitch. Chain them like `Mic → Noise suppression → Gate → EQ → Compressor → Headphones`, split one chain to several outputs, or wire several sources into one pedal to mix them.
  - 🧹 **Noise suppression**: learns your background noise (fans, hiss, hum) and removes it.
  - 🚪 **Noise gate**: silences quiet noise between words.
  - 🎚 **Equalizer**: 6 bands plus low cut.
  - 🗜 **Compressor**: evens out the volume.
  - 🧱 **Limiter**: nothing gets louder than the ceiling.
  - 🦆 **Ducker**: music or game audio gets quieter while you talk. Wire your mic into its pink trigger socket.
  - ↔️ **Stereo tools**: mono, left only/right only (fixes one-sided mics), swap, pan, width.
  - 🔁 **Delay / Echo**: echoes, or a plain delay to line audio up with video.
  - 🏛 **Reverb**: room, hall or bathroom sound.
  - 🐍 **De-esser**: tames harsh "sss" sounds.
  - 🎭 **Voice changer**: pitch up or down, plus a robot voice (presets: Deep, Chipmunk, Robot, Monster).
  - 📏 **Auto-gain**: keeps your volume steady without boosting silence.
  - 🌀 **Chorus / Flanger / Phaser**: the classic swirly guitar-pedal sounds.
  - 🔥 **Distortion**: overdrive, fuzz, bitcrusher and radio/walkie-talkie.
  - 🎚 **Gain / Mixer**: a volume knob; wire several sources in to mix them.
  - 📊 **Spectrum analyzer**: a live picture of your sound's frequencies.
- **Expert mode** for the Equalizer, Compressor and Noise gate (tick **Expert mode** in the pedal's Edit panel). Basic mode stays as simple as before.
  - **Equalizer**: a full-window editor with a live picture of your sound before and after. Double-click to add bands (up to 24), drag points, scroll on a point to change its width. Each band can be a low/high cut (6–48 dB/oct), shelf, bell, notch or band pass; change only the left, right, mid or side; be **dynamic** (only acts when that range gets loud, great for harsh "s" sounds or boomy notes); or be soloed to hear just that range. Plus an output volume.
  - **Compressor**: soft knee, peak or RMS detection, ignore bass when deciding, lookahead, parallel mix, auto makeup, and a live graph showing how much it's turning down.
  - **Noise gate**: hysteresis, listen only above/below a frequency (so rumble or hiss can't open it), lookahead, and a live open/closed meter.
  - 🔀 **Switch**: one hotkey press cuts the audio, the next brings it back (fades, so no clicks). Or set it to **push-to-talk** (silent until you hold the key), **push-to-mute** (live until you hold the key), or **flip/flop**: the Switch gets two outputs, and each press of the hotkey swaps the sound between Out 1 and Out 2 (e.g. headphones ↔ speakers), with a quick fade.
  - 🎛 **Slider**: a 0–100% fader with hotkeys for up, down and silent/back.
- **Big canvas**: drag the background to move around, scroll to zoom, ⤢ to fit everything.
- **🖌 Paint**: color pedals and wires with a brush (bottom left of the canvas), and erase back to normal.
- **🧽 Echo canceller**: stops friends hearing themselves when you use speakers. Wire your mic into its top socket and whatever you send to your speakers (Discord, game, music) into its pink socket; it learns your room's echo in a few seconds and removes it, while keeping your voice when you both talk at once. Shows how much echo it's removing live.
- **⏪ Instant replay**: a destination that always keeps the last 15 s to 5 min of whatever's wired in (in memory only). Press **Save replay** or its hotkey to save it as a .wav in your recordings folder: great for funny moments without recording all the time.
- **🎛 MIDI controllers**: in Settings, turn on **Use a MIDI controller**, press **+ Add a knob or button**, move a knob or press a pad, then pick what it does. Knobs and faders set the volume of a node, a wire or a Slider pedal; pads and buttons can do any hotkey action (push-to-talk follows the pad being held). Uses Windows' own MIDI support (Linux: the kernel's).
- **📝 Notes**: sticky notes for writing on the canvas. They don't affect the audio.
- **▭ Group boxes**: a labelled, colorable box behind your pedals. Drag its title to move it and everything inside; drag its corner to resize.
- **Scenes**: save every volume, mute, bypass, Switch and Slider as a scene (Gaming, Streaming, Quiet…) and switch between them from the top bar or with a hotkey.
- **Undo / redo**: ↶ ↷ in the top bar, or Ctrl+Z / Ctrl+Y.
- **🔇 Mute all**: one button (or hotkey) silences every output. Recorders keep recording.
- **Share setups**: Settings → Share & setup exports your board to a `.soundsocket` file and imports a friend's. Devices are matched by name. Soundboard sound files aren't included.
- **Tray icon** (Windows): SoundSocket sits next to the clock. Double-click to open; right-click for Mute all, Restart engine and Quit.
- **Snapping** (Settings → Canvas): pedals snap to the grid when you drag them.
- **Recorder**: add a Recorder node, wire things into it, press Record. Saves `.wav` files.
- **Audio monitoring** (optional): hear any source in your headphones with one button.
- **Restart audio engine** button and hotkey. The engine also restarts by itself when a device is unplugged or plugged back in.
- **Hotkeys** for record, restart engine, mute/unmute a node or wire, pedal on/bypass, monitor on/off, push-to-talk, scenes, soundboard sounds and mute all. On Windows they work everywhere, even in games.
- **Start with your computer** (optional), quietly in the background.
- **Custom virtual devices** (Linux): make new "SoundSocket" outputs and mics that other apps (Discord, OBS…) can pick.
- **One-press updates** from inside the app.

## Install

Go to the [Releases page](https://github.com/zck222142-dev/soundsocket/releases/latest) and download the installer for your system:

| System | Download | Then |
|---|---|---|
| **Windows 10 / 11** | `SoundSocket-Setup.exe` | Double-click it and press **Install**. |
| **Linux** (Ubuntu, Mint, Pop!_OS, Debian…) | `SoundSocket-linux-x64.deb` | Double-click it and press **Install** in the Software app. |
| Other Linux | `SoundSocket-linux-x64.tar.gz` | Unpack anywhere and run `SoundSocket`. |

After that, SoundSocket is in your Start menu / apps menu like any other app.

- **Windows:** it installs just for you (no admin prompt) and shows up in **Settings → Apps → Installed apps**, where you can uninstall it. Windows may show a blue "Windows protected your PC" box because the installer isn't code-signed. Click **More info → Run anyway**.
- **Linux:** remove it like any other app from the Software app, or with `sudo apt remove soundsocket`.

The window is a page that SoundSocket serves only on your own PC (`http://127.0.0.1:8417`). Other computers can't reach it. If you close the window, audio keeps running. Open SoundSocket again to bring the window back. To stop it completely, use **Settings → Quit**.

## Using it

1. Click a source on the left (for example **Mic / Input**) and a destination (for example **Output**), or drag them onto the canvas where you want them.
2. Pick the device in each node's dropdown.
3. Drag from the teal dot on the source to the destination.
4. To add effects, drop pedals from the left panel between them: drag source → pedal → pedal → destination. Turn the knobs right on the pedal, click **Edit** for every setting, and press the footswitch to bypass it. Click a wire to change its volume.

### Updating

When a new version is out, an **Update** button appears in the top bar. Press it. SoundSocket downloads the update, closes, installs it and opens again. On Linux you'll be asked for your password once.

### Hotkeys on Linux

Linux doesn't let apps grab keys system-wide, so hotkeys only work while the SoundSocket window is focused. For keys that work everywhere, add a custom shortcut in your desktop's keyboard settings that runs:

```
/path/to/SoundSocket --action record
/path/to/SoundSocket --action restart
```

## Limits right now

- **Brand-new virtual devices on Windows** need a signed audio driver, so SoundSocket uses VB-Cable for that (one cable is free; more cost about $15 once from VB-Audio).
- **App audio and the Discord source** need Windows 11 on Windows (Microsoft's per-app capture isn't in Windows 10). On Windows 10, set the app's output to a VB-Cable and add that cable as a Mic / Input node.
- Mac isn't supported.

## VB-Cable

On Windows, SoundSocket uses **VB-Cable**, a virtual audio cable made by VB-Audio ([vb-cable.com](https://vb-cable.com)), so Discord and other apps can hear it as a mic. It's included unchanged, as VB-Audio's licensing allows, and installed with their own setup:

- New installs: `SoundSocket-Setup.exe` installs it (the box is ticked by default).
- Already have SoundSocket: **Settings → VB-Cable → Install VB-Cable**.

Restart your PC afterwards. Then add the **🔌 CABLE Input** node, wire your chain into it, and pick **"CABLE Output"** as your mic in Discord.

**VB-CABLE is a donationware, all participations are welcome.** If it's useful to you, consider supporting VB-Audio at [vb-cable.com](https://vb-cable.com).

To remove VB-Cable, run VB-Audio's setup again and choose to remove the driver (or remove it in Device Manager). Uninstalling SoundSocket leaves VB-Cable in place, in case other apps use it.

### Mic plug-in (backup)

If VB-Cable doesn't work for you, switch on **Settings → Mic plug-in (backup)**. It installs a small SoundSocket add-on onto your real mic, so Discord hears SoundSocket through that mic, with no extra driver. Remove it there before uninstalling SoundSocket.

## Building from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download).

```
dotnet build SoundSocket.sln
dotnet test SoundSocket.sln
dotnet run --project src/SoundSocket
```

On Linux you also need `libpulse` and `pactl`. Almost every desktop distro already has them, including PipeWire-based ones.

### Making a release

Change `<Version>` in `src/SoundSocket/SoundSocket.csproj` (for example to `0.3.0`) and push to `main`. GitHub Actions sees that there's no release for that version yet, builds the Windows installer, the Linux .deb and the update files, and publishes the release as `v0.3.0`. This takes about 5 minutes. After that, everyone's Update button offers the new version.

You can also publish a release by hand on GitHub. The build then attaches the files to it.

## How it's made

- C# / .NET 8, using only Microsoft's own libraries.
- Windows audio: WASAPI (Windows' own audio system), with our own code to talk to it. App capture uses Windows' process loopback feature (Windows 11).
- Linux audio: the PulseAudio API, which PipeWire also provides.
- Effects are written from the math. For example, the EQ filters follow the well-known "Audio EQ Cookbook" formulas.
- The window is plain HTML/CSS/JavaScript with no outside libraries.

Settings live in `%APPDATA%\SoundSocket` (Windows) or `~/.config/soundsocket` (Linux), along with a log file.
