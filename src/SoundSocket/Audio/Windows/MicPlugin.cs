using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using Microsoft.Win32;
using SoundSocket.Dsp;
using SoundSocket.Platform;

namespace SoundSocket.Audio.Windows;

public sealed record MicPluginStatus(string DeviceId, string Name, bool IsDefault, bool Installed, bool Connected);

/// <summary>
/// Talks to the SoundSocket mic plug-in (micplugin/, a Windows audio processing object installed
/// on a microphone). Layout must match micplugin/src/SharedLayout.h exactly.
/// </summary>
[SupportedOSPlatform("windows")]
public static class MicPlugin
{
    public const string Clsid = "{BBD65C7C-72C1-49D3-AE98-81AEB55D3A08}";

    // ---- shared memory layout (see SharedLayout.h) ----
    internal const uint Magic = 0x504D5353;
    internal const int CapacityFrames = 32768;
    internal const int HeaderBytes = 128;
    internal const int RingBytes = CapacityFrames * 2 * sizeof(float);
    internal const int TotalBytes = HeaderBytes + 2 * RingBytes;
    internal const int OffMagic = 0, OffSampleRate = 8, OffApoHeartbeat = 24, OffAppHeartbeat = 32;
    internal const int OffMicWrite = 40, OffOutWrite = 56, OffOutRead = 64;
    internal const int OffRingA = HeaderBytes, OffRingB = HeaderBytes + RingBytes;
    internal const long AliveMs = 300;

    internal const string FxPropsGuid = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d}";
    internal const string EfxKey = FxPropsGuid + ",7";            // endpoint effect (one)
    internal const string CompositeEfxKey = FxPropsGuid + ",15";  // endpoint effects (list, newer Windows)
    internal const string CaptureRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture";

    /// <summary>"{0.0.1.00000000}.{abc…}" → "{abc…}" (lowercase).</summary>
    public static string EndpointGuid(string deviceId)
    {
        int dot = deviceId.LastIndexOf("}.", StringComparison.Ordinal);
        return (dot >= 0 ? deviceId[(dot + 2)..] : deviceId).ToLowerInvariant();
    }

    public static string? DefaultCaptureId()
    {
        try
        {
            var en = Wasapi.CreateEnumerator();
            try
            {
                en.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out var dev);
                dev.GetId(out var id);
                Wasapi.Release(dev);
                return id;
            }
            finally { Wasapi.Release(en); }
        }
        catch { return null; }
    }

    public static string? Resolve(string? deviceId) => BackendFactory.IsDefault(deviceId) ? DefaultCaptureId() : deviceId;

    /// <summary>True if the plug-in is set up on this mic (reads the registry, no admin needed).</summary>
    public static bool IsInstalled(string? deviceId)
    {
        var id = Resolve(deviceId);
        if (id == null) return false;
        try
        {
            using var fx = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{EndpointGuid(id)}\FxProperties");
            if (fx == null) return false;
            foreach (var name in fx.GetValueNames())
            {
                var v = fx.GetValue(name);
                if (v is string s && s.Equals(Clsid, StringComparison.OrdinalIgnoreCase)) return true;
                if (v is string[] list && list.Any(x => x.Equals(Clsid, StringComparison.OrdinalIgnoreCase))) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>True if the plug-in is running right now (some app is using the mic).</summary>
    public static bool IsConnected(string? deviceId)
    {
        var id = Resolve(deviceId);
        if (id == null) return false;
        using var b = SharedBridge.TryOpen(EndpointGuid(id));
        return b != null && b.ApoAlive;
    }

    public static List<MicPluginStatus> Status(IAudioBackend backend) =>
        backend.GetInputs().Select(d => new MicPluginStatus(d.Id, d.Name, d.IsDefault, IsInstalled(d.Id), IsConnected(d.Id))).ToList();

    /// <summary>
    /// Runs "SoundSocket --mic-plugin install|uninstall &lt;id&gt;" as admin (Windows shows a prompt).
    /// </summary>
    public static async Task<string> RunElevatedAsync(string action, string deviceId)
    {
        var resultFile = Path.Combine(AppPaths.ConfigDir, "micplugin-result.txt");
        try { File.Delete(resultFile); } catch { }
        var psi = new ProcessStartInfo(AppPaths.ExePath, $"--mic-plugin {action} \"{deviceId}\"")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process? p;
        try { p = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return "You said no to the admin prompt, so nothing changed.";
        }
        if (p == null) return "Couldn't start the installer.";
        using (p)
        {
            var exited = p.WaitForExitAsync();
            if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromMinutes(2))) != exited)
                return "The installer is taking too long. Check again in a moment.";
        }
        try { return File.ReadAllText(resultFile); }
        catch { return "Finished."; }
    }
}

/// <summary>An open view of one mic's shared memory.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class SharedBridge : IDisposable
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _p;

    private SharedBridge(MemoryMappedFile mmf, MemoryMappedViewAccessor view)
    {
        _mmf = mmf;
        _view = view;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _p);
        _p += view.PointerOffset;
    }

    /// <summary>Opens it if the plug-in has created it (it exists while an app uses the mic).</summary>
    public static SharedBridge? TryOpen(string endpointGuid)
    {
        try
        {
            var mmf = MemoryMappedFile.OpenExisting($@"Global\SoundSocketMic-{endpointGuid}", MemoryMappedFileRights.ReadWrite);
            var view = mmf.CreateViewAccessor(0, MicPlugin.TotalBytes, MemoryMappedFileAccess.ReadWrite);
            var b = new SharedBridge(mmf, view);
            if (b.U32(MicPlugin.OffMagic) != MicPlugin.Magic) { b.Dispose(); return null; }
            return b;
        }
        catch { return null; }
    }

    private uint U32(int off) => Volatile.Read(ref *(uint*)(_p + off));
    private long I64(int off) => Volatile.Read(ref *(long*)(_p + off));
    private void SetI64(int off, long v) => Volatile.Write(ref *(long*)(_p + off), v);

    public int SampleRate => (int)Math.Clamp(U32(MicPlugin.OffSampleRate), 8000u, 384000u);
    public bool ApoAlive => Environment.TickCount64 - I64(MicPlugin.OffApoHeartbeat) < 1000;
    public long MicWrite => I64(MicPlugin.OffMicWrite);
    public void Heartbeat() => SetI64(MicPlugin.OffAppHeartbeat, Environment.TickCount64);

    /// <summary>Copies mic frames [from, from+frames) out of ring A (interleaved stereo).</summary>
    public void ReadMic(long from, Span<float> dest)
    {
        var ring = (float*)(_p + MicPlugin.OffRingA);
        int frames = dest.Length / 2;
        const int mask = MicPlugin.CapacityFrames - 1;
        for (int i = 0; i < frames; i++)
        {
            int slot = (int)((from + i) & mask) * 2;
            dest[i * 2] = ring[slot];
            dest[i * 2 + 1] = ring[slot + 1];
        }
    }

    /// <summary>Adds processed audio to ring B. Drops it if the plug-in isn't keeping up.</summary>
    public void WriteOut(ReadOnlySpan<float> src)
    {
        long w = I64(MicPlugin.OffOutWrite), r = I64(MicPlugin.OffOutRead);
        int frames = src.Length / 2;
        if (w - r + frames > MicPlugin.CapacityFrames / 2) return; // plug-in not reading: don't overrun
        var ring = (float*)(_p + MicPlugin.OffRingB);
        const int mask = MicPlugin.CapacityFrames - 1;
        for (int i = 0; i < frames; i++)
        {
            int slot = (int)((w + i) & mask) * 2;
            ring[slot] = src[i * 2];
            ring[slot + 1] = src[i * 2 + 1];
        }
        SetI64(MicPlugin.OffOutWrite, w + frames);
    }

    public void Dispose()
    {
        if (_p != null) { _view.SafeMemoryMappedViewHandle.ReleasePointer(); _p = null; }
        _view.Dispose();
        _mmf.Dispose();
    }
}

/// <summary>
/// A microphone with the plug-in on it: reads what the real mic hears from the plug-in (so we
/// never hear our own processed audio back). Also keeps the mic open so the plug-in keeps running.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PluginCaptureStream : IAudioStream
{
    private readonly string _deviceId;
    private readonly CaptureCallback _callback;
    private WasapiCaptureStream? _keepAlive;
    private Thread? _thread;
    private volatile bool _run;

    public event Action<Exception>? Faulted;

    public PluginCaptureStream(string deviceId, CaptureCallback callback)
    {
        _deviceId = deviceId;
        _callback = callback;
    }

    public void Start()
    {
        // Opening the mic ourselves makes Windows run the plug-in even when Discord isn't open.
        _keepAlive = new WasapiCaptureStream(_deviceId, loopback: false, _ => { });
        _keepAlive.Faulted += e => Faulted?.Invoke(e);
        _keepAlive.Start();
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "SoundSocket plug-in mic", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Loop()
    {
        var guid = MicPlugin.EndpointGuid(_deviceId);
        SharedBridge? bridge = null;
        StereoResampler? resampler = null;
        int rate = 0;
        long read = -1;
        var buf = new float[MicPlugin.CapacityFrames * 2];
        try
        {
            while (_run)
            {
                Thread.Sleep(5);
                if (bridge == null)
                {
                    bridge = SharedBridge.TryOpen(guid);
                    if (bridge == null) { Thread.Sleep(200); continue; }
                    read = -1;
                }
                if (bridge.SampleRate <= 0) continue; // the plug-in hasn't started yet
                if (bridge.SampleRate != rate)
                {
                    rate = bridge.SampleRate;
                    resampler = new StereoResampler(rate, AudioFormat.SampleRate);
                }
                long w = bridge.MicWrite;
                if (read < 0 || w - read > MicPlugin.CapacityFrames / 2 || w < read) read = Math.Max(0, w - 480);
                int frames = (int)Math.Min(w - read, MicPlugin.CapacityFrames / 4);
                if (frames <= 0)
                {
                    if (!bridge.ApoAlive) { bridge.Dispose(); bridge = null; }
                    continue;
                }
                var span = buf.AsSpan(0, frames * 2);
                bridge.ReadMic(read, span);
                read += frames;
                _callback(resampler!.Process(span));
            }
        }
        catch (Exception e)
        {
            if (_run) Faulted?.Invoke(e);
        }
        finally { bridge?.Dispose(); }
    }

    public void Dispose()
    {
        _run = false;
        _thread?.Join(1000);
        _keepAlive?.Dispose();
    }
}

/// <summary>"Send to Discord mic": hands processed audio to the plug-in, which gives it to apps.</summary>
[SupportedOSPlatform("windows")]
internal sealed class MicSendStream : IAudioStream
{
    private readonly string _deviceId;
    private readonly RenderCallback _callback;
    private Thread? _thread;
    private volatile bool _run;

    public event Action<Exception>? Faulted;

    public MicSendStream(string deviceId, RenderCallback callback)
    {
        _deviceId = deviceId;
        _callback = callback;
    }

    public void Start()
    {
        if (!MicPlugin.IsInstalled(_deviceId))
            throw new InvalidOperationException("The mic plug-in isn't on this mic yet. Install it in Settings → Discord mic plug-in.");
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "SoundSocket send to mic", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Loop()
    {
        var guid = MicPlugin.EndpointGuid(_deviceId);
        SharedBridge? bridge = null;
        StereoResampler? resampler = null;
        int rate = 0;
        const int chunk = 480; // 10 ms at 48 kHz
        var buf = new float[chunk * 2];
        var clock = Stopwatch.StartNew();
        long done = 0;
        try
        {
            while (_run)
            {
                Thread.Sleep(2);
                bridge ??= SharedBridge.TryOpen(guid);
                if (bridge != null && bridge.SampleRate > 0 && bridge.SampleRate != rate)
                {
                    rate = bridge.SampleRate;
                    resampler = new StereoResampler(AudioFormat.SampleRate, rate);
                }
                long due = (long)(clock.Elapsed.TotalSeconds * AudioFormat.SampleRate) - done;
                if (due > AudioFormat.SampleRate) { done += due - AudioFormat.SampleRate; due = AudioFormat.SampleRate; }
                while (due >= chunk && _run)
                {
                    _callback(buf); // always pull, so the wires keep flowing
                    if (bridge != null && resampler != null)
                    {
                        bridge.Heartbeat(); // tells the plug-in to use our audio
                        bridge.WriteOut(resampler.Process(buf));
                    }
                    done += chunk;
                    due -= chunk;
                }
                if (bridge != null && !bridge.ApoAlive) { bridge.Dispose(); bridge = null; }
            }
        }
        catch (Exception e)
        {
            if (_run) Faulted?.Invoke(e);
        }
        finally { bridge?.Dispose(); }
    }

    public void Dispose()
    {
        _run = false;
        _thread?.Join(1000);
    }
}
