using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SoundSocket.Audio.Windows;

[SupportedOSPlatform("windows")]
public sealed class WasapiBackend : IAudioBackend
{
    public string Name => "Windows (WASAPI)";

    /// <summary>
    /// Per-app capture uses Windows' "process loopback" feature, which arrived in Windows 10
    /// version 2004 (build 19041). OBS's Application Audio Capture uses the same feature.
    /// </summary>
    public const int AppCaptureMinBuild = 19041;
    public bool SupportsAppCapture => Environment.OSVersion.Version.Build >= AppCaptureMinBuild;

    public bool SupportsVirtualDevices => false;

    public IReadOnlyList<DeviceInfo> GetInputs() => List(EDataFlow.Capture);
    public IReadOnlyList<DeviceInfo> GetOutputs() => List(EDataFlow.Render);
    public IReadOnlyList<DeviceInfo> GetLoopbacks() => List(EDataFlow.Render);

    private static List<DeviceInfo> List(EDataFlow flow)
    {
        var result = new List<DeviceInfo>();
        var en = Wasapi.CreateEnumerator();
        IMMDeviceCollection? coll = null;
        try
        {
            string? defaultId = null;
            try
            {
                en.GetDefaultAudioEndpoint(flow, ERole.Console, out var def);
                def.GetId(out defaultId);
                Wasapi.Release(def);
            }
            catch (COMException) { /* no default device */ }

            en.EnumAudioEndpoints(flow, Wasapi.DEVICE_STATE_ACTIVE, out coll);
            coll.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                coll.Item(i, out var dev);
                try
                {
                    dev.GetId(out var id);
                    result.Add(new DeviceInfo(id, Wasapi.GetFriendlyName(dev), id == defaultId));
                }
                finally { Wasapi.Release(dev); }
            }
        }
        finally
        {
            Wasapi.Release(coll);
            Wasapi.Release(en);
        }
        return result.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name).ToList();
    }

    /// <summary>Apps with a window. The id is the program name (e.g. "chrome"), so it survives restarts.</summary>
    public IReadOnlyList<AppInfo> GetApps()
    {
        var list = new List<AppInfo>();
        var self = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == self || p.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(p.MainWindowTitle)) continue;
                list.Add(new AppInfo(p.ProcessName, $"{p.ProcessName} — {p.MainWindowTitle}"));
            }
            catch { /* process exited or access denied */ }
            finally { p.Dispose(); }
        }
        return list.GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                   .OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IAudioStream OpenCapture(SourceKind kind, string? id, CaptureCallback callback) => kind switch
    {
        SourceKind.App => new ProcessLoopbackStream(id ?? "", callback),
        SourceKind.Loopback => new WasapiCaptureStream(id, loopback: true, callback),
        // A mic with the SoundSocket plug-in: read the real mic through the plug-in.
        _ when MicPlugin.IsInstalled(id) => new PluginCaptureStream(MicPlugin.Resolve(id)!, callback),
        _ => new WasapiCaptureStream(id, loopback: false, callback),
    };

    /// <summary>The VB-Cable playback device ("CABLE Input"), if VB-Cable is installed.</summary>
    public DeviceInfo? FindVbCable() =>
        GetOutputs().FirstOrDefault(d => d.Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase)
                                      || d.Name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase));

    public IAudioStream OpenMicSend(string? deviceId, RenderCallback callback)
    {
        // VB-Cable: play into "CABLE Input"; Discord picks "CABLE Output" as its mic.
        if (deviceId == "vbcable")
        {
            var cable = FindVbCable() ?? throw new InvalidOperationException("VB-Cable isn't installed (or needs a PC restart). Install it with SoundSocket-Setup.exe.");
            return new WasapiRenderStream(cable.Id, callback);
        }
        var id = MicPlugin.Resolve(deviceId) ?? throw new InvalidOperationException("Pick the mic that has the SoundSocket plug-in.");
        return new MicSendStream(id, callback);
    }

    public IAudioStream OpenRender(string? deviceId, RenderCallback callback) => new WasapiRenderStream(deviceId, callback);

    public IReadOnlyList<string> EnsureVirtualDevices(IEnumerable<string> names) =>
        names.Any() ? ["Virtual devices on Windows need a signed audio driver, which SoundSocket doesn't have yet."] : [];

    public void RemoveVirtualDevice(string name) { }

    public void Dispose() { }

    internal static IMMDevice GetDevice(string? id, EDataFlow flow)
    {
        var en = Wasapi.CreateEnumerator();
        try
        {
            IMMDevice dev;
            if (BackendFactory.IsDefault(id)) en.GetDefaultAudioEndpoint(flow, ERole.Console, out dev);
            else en.GetDevice(id!, out dev);
            return dev;
        }
        finally { Wasapi.Release(en); }
    }

    internal static IAudioClient Activate(IMMDevice dev)
    {
        var iid = Wasapi.IID_IAudioClient;
        dev.Activate(ref iid, Wasapi.CLSCTX_ALL, IntPtr.Zero, out var obj);
        return (IAudioClient)obj;
    }
}

/// <summary>
/// Shared code for audio threads: runs a loop on its own high-priority thread and reports
/// whether opening worked back to Start().
/// </summary>
[SupportedOSPlatform("windows")]
internal abstract class WasapiThreadStream : IAudioStream
{
    private Thread? _thread;
    private readonly ManualResetEventSlim _ready = new();
    private Exception? _openError;
    protected volatile bool Running;

    public event Action<Exception>? Faulted;

    protected abstract string ThreadName { get; }

    /// <summary>Open the device. Called on the audio thread.</summary>
    protected abstract void Open();

    /// <summary>The audio loop. Return when Running becomes false.</summary>
    protected abstract void Loop();

    /// <summary>Release everything. Called on the audio thread.</summary>
    protected abstract void Close();

    public void Start()
    {
        Running = true;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = ThreadName, Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(10)))
        {
            Running = false;
            throw new TimeoutException("The audio device took too long to open.");
        }
        if (_openError != null)
        {
            _thread.Join(2000);
            throw _openError;
        }
    }

    private void ThreadMain()
    {
        int taskIndex = 0;
        IntPtr mmcss = IntPtr.Zero;
        try { mmcss = Wasapi.AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex); } catch { }
        bool opened = false;
        try
        {
            Open();
            opened = true;
            _ready.Set();
            Loop();
        }
        catch (Exception e)
        {
            if (!opened) { _openError = e; _ready.Set(); }
            else if (Running) Faulted?.Invoke(e);
        }
        finally
        {
            try { Close(); } catch { }
            if (mmcss != IntPtr.Zero) try { Wasapi.AvRevertMmThreadCharacteristics(mmcss); } catch { }
        }
    }

    public void Dispose()
    {
        Running = false;
        _thread?.Join(2000);
    }
}

/// <summary>Captures from a microphone, or everything playing on an output (loopback).</summary>
[SupportedOSPlatform("windows")]
internal class WasapiCaptureStream : WasapiThreadStream
{
    private readonly string? _deviceId;
    private readonly bool _loopback;
    private readonly CaptureCallback _callback;
    protected IAudioClient? Client;
    private IAudioCaptureClient? _capture;
    private AutoResetEvent? _event;
    private float[] _convert = new float[4096];
    protected bool Pcm16;

    public WasapiCaptureStream(string? deviceId, bool loopback, CaptureCallback callback)
    {
        _deviceId = deviceId;
        _loopback = loopback;
        _callback = callback;
    }

    protected override string ThreadName => _loopback ? "SoundSocket loopback" : "SoundSocket capture";

    protected virtual IAudioClient CreateClient(out uint flags, out IntPtr format)
    {
        var dev = WasapiBackend.GetDevice(_deviceId, _loopback ? EDataFlow.Render : EDataFlow.Capture);
        try
        {
            flags = Wasapi.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | Wasapi.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                  | Wasapi.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY
                  | (_loopback ? Wasapi.AUDCLNT_STREAMFLAGS_LOOPBACK : 0);
            format = Wasapi.AllocFloatFormat();
            return WasapiBackend.Activate(dev);
        }
        finally { Wasapi.Release(dev); }
    }

    protected override void Open()
    {
        Client = CreateClient(out uint flags, out IntPtr format);
        try
        {
            Client.Initialize(Wasapi.AUDCLNT_SHAREMODE_SHARED, flags, 1_000_000 /* 100 ms */, 0, format, IntPtr.Zero);
        }
        finally { Marshal.FreeCoTaskMem(format); }

        _event = new AutoResetEvent(false);
        Client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
        var iid = Wasapi.IID_IAudioCaptureClient;
        Client.GetService(ref iid, out var svc);
        _capture = (IAudioCaptureClient)svc;
        Client.Start();
    }

    protected override unsafe void Loop()
    {
        int ch = AudioFormat.Channels;
        while (Running)
        {
            // Wait for the device, but wake up anyway: loopback sends nothing while it's silent.
            _event!.WaitOne(20);
            while (Running)
            {
                _capture!.GetNextPacketSize(out uint packet);
                if (packet == 0) break;
                _capture.GetBuffer(out IntPtr data, out uint frames, out uint bufFlags, out _, out _);
                int samples = (int)frames * ch;
                if (_convert.Length < samples) _convert = new float[samples * 2];
                var span = _convert.AsSpan(0, samples);

                if ((bufFlags & Wasapi.AUDCLNT_BUFFERFLAGS_SILENT) != 0) span.Clear();
                else if (Pcm16)
                {
                    var src = new ReadOnlySpan<short>((void*)data, samples);
                    for (int i = 0; i < samples; i++) span[i] = src[i] / 32768f;
                }
                else new ReadOnlySpan<float>((void*)data, samples).CopyTo(span);

                _capture.ReleaseBuffer(frames);
                _callback(span);
            }
        }
    }

    protected override void Close()
    {
        try { Client?.Stop(); } catch { }
        Wasapi.Release(_capture);
        Wasapi.Release(Client);
        _event?.Dispose();
    }
}

/// <summary>
/// Captures just one app's audio (and its child processes). Uses Windows 11's
/// "process loopback" feature, so no driver is needed.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ProcessLoopbackStream : WasapiCaptureStream
{
    private readonly string _appId;

    public ProcessLoopbackStream(string appId, CaptureCallback callback) : base(null, loopback: true, callback)
    {
        _appId = appId;
        Pcm16 = true;
    }

    protected override string ThreadName => "SoundSocket app capture";

    protected override IAudioClient CreateClient(out uint flags, out IntPtr format)
    {
        if (Environment.OSVersion.Version.Build < WasapiBackend.AppCaptureMinBuild)
            throw new PlatformNotSupportedException("Capturing a single app needs Windows 10 version 2004 or newer.");

        int pid = FindProcess(_appId) ?? throw new InvalidOperationException(
            _appId.Equals("discord", StringComparison.OrdinalIgnoreCase)
                ? "Discord isn't running. Open Discord; SoundSocket will pick it up."
                : $"\"{_appId}\" isn't running. Start it, then restart the engine.");

        var ap = new AudioClientActivationParams { ActivationType = 1, TargetProcessId = (uint)pid, ProcessLoopbackMode = 0 };
        int apSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr apPtr = Marshal.AllocHGlobal(apSize);
        IntPtr pvPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
        try
        {
            Marshal.StructureToPtr(ap, apPtr, false);
            var pv = new PropVariant { vt = 65 /* VT_BLOB */, p1 = (IntPtr)apSize, p2 = apPtr };
            Marshal.StructureToPtr(pv, pvPtr, false);

            var handler = new ActivationHandler();
            var iid = Wasapi.IID_IAudioClient;
            ProcessLoopbackNative.ActivateAudioInterfaceAsync(
                ProcessLoopbackNative.VirtualDeviceProcessLoopback, ref iid, pvPtr, handler, out var op);
            if (!handler.Result.Task.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Windows didn't answer the app capture request.");
            Wasapi.Release(op);

            flags = Wasapi.AUDCLNT_STREAMFLAGS_LOOPBACK | Wasapi.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | Wasapi.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM;
            format = Wasapi.AllocPcm16Format();
            return handler.Result.Task.Result;
        }
        catch (AggregateException ae) when (ae.InnerException != null)
        {
            throw ae.InnerException;
        }
        finally
        {
            Marshal.FreeHGlobal(apPtr);
            Marshal.FreeHGlobal(pvPtr);
        }
    }

    /// <summary>"discord" means whichever Discord is running (normal, PTB, Canary).</summary>
    internal static readonly string[] DiscordNames = ["Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment"];

    /// <summary>Finds the main (windowed) process for an app name like "chrome".</summary>
    private static int? FindProcess(string name)
    {
        if (name.Equals("discord", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var n in DiscordNames)
                if (FindOne(n) is int pid) return pid;
            return null;
        }
        return FindOne(name);
    }

    private static int? FindOne(string name)
    {
        var procs = Process.GetProcessesByName(name);
        try
        {
            var main = procs.FirstOrDefault(p => { try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; } })
                       ?? procs.FirstOrDefault();
            return main?.Id;
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }
}

/// <summary>Plays audio to an output device.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiRenderStream : WasapiThreadStream
{
    private readonly string? _deviceId;
    private readonly RenderCallback _callback;
    private IAudioClient? _client;
    private IAudioRenderClient? _render;
    private AutoResetEvent? _event;
    private uint _bufferFrames;

    public WasapiRenderStream(string? deviceId, RenderCallback callback)
    {
        _deviceId = deviceId;
        _callback = callback;
    }

    protected override string ThreadName => "SoundSocket output";

    protected override void Open()
    {
        var dev = WasapiBackend.GetDevice(_deviceId, EDataFlow.Render);
        try { _client = WasapiBackend.Activate(dev); }
        finally { Wasapi.Release(dev); }

        var fmt = Wasapi.AllocFloatFormat();
        try
        {
            uint flags = Wasapi.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | Wasapi.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | Wasapi.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            _client.Initialize(Wasapi.AUDCLNT_SHAREMODE_SHARED, flags, 300_000 /* 30 ms */, 0, fmt, IntPtr.Zero);
        }
        finally { Marshal.FreeCoTaskMem(fmt); }

        _client.GetBufferSize(out _bufferFrames);
        _event = new AutoResetEvent(false);
        _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
        var iid = Wasapi.IID_IAudioRenderClient;
        _client.GetService(ref iid, out var svc);
        _render = (IAudioRenderClient)svc;

        // Start with a buffer of silence so the device doesn't glitch at the start.
        _render.GetBuffer(_bufferFrames, out _);
        _render.ReleaseBuffer(_bufferFrames, Wasapi.AUDCLNT_BUFFERFLAGS_SILENT);
        _client.Start();
    }

    protected override unsafe void Loop()
    {
        while (Running)
        {
            _event!.WaitOne(50);
            if (!Running) break;
            _client!.GetCurrentPadding(out uint padding);
            uint frames = _bufferFrames - padding;
            if (frames == 0) continue;
            _render!.GetBuffer(frames, out IntPtr data);
            var span = new Span<float>((void*)data, (int)frames * AudioFormat.Channels);
            _callback(span);
            _render.ReleaseBuffer(frames, 0);
        }
    }

    protected override void Close()
    {
        try { _client?.Stop(); } catch { }
        Wasapi.Release(_render);
        Wasapi.Release(_client);
        _event?.Dispose();
    }
}
