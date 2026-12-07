// The shared memory between the SoundSocket mic plug-in (inside Windows' audio engine) and the
// SoundSocket app. The C# side (MicPlugin.cs) uses the exact same offsets — change both together.
//
//   Name:   Global\SoundSocketMic-{endpoint-guid}   (created by the plug-in)
//   Ring A: mic audio, plug-in -> SoundSocket   (what the real mic hears)
//   Ring B: processed audio, SoundSocket -> plug-in   (what apps like Discord get)
//
// Both rings hold interleaved stereo 32-bit float at the mic's sample rate (SampleRate field).
#pragma once
#include <cstdint>

namespace SharedLayout
{
    constexpr uint32_t Magic = 0x504D5353;      // "SSMP"
    constexpr uint32_t Version = 1;
    constexpr uint32_t Channels = 2;
    constexpr uint32_t CapacityFrames = 32768;  // per ring, power of 2 (~0.68 s at 48 kHz)
    constexpr uint32_t HeaderBytes = 128;
    constexpr uint32_t RingBytes = CapacityFrames * Channels * sizeof(float);
    constexpr uint32_t TotalBytes = HeaderBytes + 2 * RingBytes;

    // Byte offsets inside the header
    constexpr uint32_t OffMagic = 0;         // uint32
    constexpr uint32_t OffVersion = 4;       // uint32
    constexpr uint32_t OffSampleRate = 8;    // uint32, written by plug-in
    constexpr uint32_t OffChannels = 12;     // uint32 (always 2)
    constexpr uint32_t OffCapacity = 16;     // uint32 frames per ring
    constexpr uint32_t OffApoHeartbeat = 24; // int64 GetTickCount64() ms, written by plug-in
    constexpr uint32_t OffAppHeartbeat = 32; // int64 GetTickCount64() ms, written by SoundSocket
    constexpr uint32_t OffMicWrite = 40;     // int64 frames written to ring A (plug-in)
    constexpr uint32_t OffOutWrite = 56;     // int64 frames written to ring B (SoundSocket)
    constexpr uint32_t OffOutRead = 64;      // int64 frames read from ring B (plug-in)

    constexpr uint32_t OffRingA = HeaderBytes;
    constexpr uint32_t OffRingB = HeaderBytes + RingBytes;

    // SoundSocket counts as "connected" if its heartbeat is newer than this.
    constexpr int64_t AliveMs = 300;
    // How much processed audio the plug-in tries to keep queued (frames): about 20 ms.
    constexpr int64_t TargetFrames = 960;
}
