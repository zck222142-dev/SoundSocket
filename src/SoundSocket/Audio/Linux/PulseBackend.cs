using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SoundSocket.Platform;

// Linux audio through the PulseAudio API. Modern distros run PipeWire, which speaks the same API
// (pipewire-pulse), so this works on both. Devices are listed with the standard "pactl" tool.
namespace SoundSocket.Audio.Linux;

[SupportedOSPlatform("linux")]
public sealed class PulseBackend : IAudioBackend
{
    private const string VirtualPrefix = "soundsocket_";

    public string Name => "Linux (PulseAudio / PipeWire)";
    public bool SupportsAppCapture => false;
    public bool SupportsVirtualDevices => true;

    public IReadOnlyList<DeviceInfo> GetInputs() =>
        ListDevices("sources", Pactl.DefaultSource()).Where(d => !d.Id.EndsWith(".monitor")).ToList();

    public IReadOnlyList<DeviceInfo> GetOutputs() => ListDevices("sinks", Pactl.DefaultSink());

    /// <summary>Every output has a ".monitor" source that hears what it plays.</summary>
    public IReadOnlyList<DeviceInfo> GetLoopbacks()
    {
        var defSink = Pactl.DefaultSink();
        return ListDevices("sources", defSink == null ? null : defSink + ".monitor")
            .Where(d => d.Id.EndsWith(".monitor")).ToList();
    }

    public IReadOnlyList<AppInfo> GetApps() => [];

    private static List<DeviceInfo> ListDevices(string what, string? defaultName)
    {
        var list = new List<DeviceInfo>();
        string? name = null;
        foreach (var raw in Pactl.Run("list", what).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Name: ")) name = line[6..];
            else if (line.StartsWith("Description: ") && name != null)
            {
                list.Add(new DeviceInfo(name, line[13..], name == defaultName));
                name = null;
            }
        }
        return list.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name).ToList();
    }

    public IAudioStream OpenCapture(SourceKind kind, string? id, CaptureCallback callback)
    {
        if (kind == SourceKind.App)
            throw new PlatformNotSupportedException("Single-app capture isn't on Linux yet. Set the app's output to a SoundSocket virtual device instead.");
        string? dev = BackendFactory.IsDefault(id) ? null : id;
        if (kind == SourceKind.Loopback && dev == null)
        {
            var sink = Pactl.DefaultSink();
            dev = sink == null ? null : sink + ".monitor";
        }
        return new PulseCaptureStream(dev, callback);
    }

    public IAudioStream OpenRender(string? deviceId, RenderCallback callback) =>
        new PulseRenderStream(BackendFactory.IsDefault(deviceId) ? null : deviceId, callback);

    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        return VirtualPrefix + sb.ToString().Trim('_');
    }

    /// <summary>
    /// Each virtual device = a "null sink" (an output apps can play into) plus a "remapped source"
    /// so it also shows up as a normal microphone in apps like Discord.
    /// </summary>
    public IReadOnlyList<string> EnsureVirtualDevices(IEnumerable<string> names)
    {
        var errors = new List<string>();
        string sinks, sources;
        try
        {
            sinks = Pactl.Run("list", "short", "sinks");
            sources = Pactl.Run("list", "short", "sources");
        }
        catch (Exception e)
        {
            return [$"Couldn't talk to the sound server: {e.Message}"];
        }

        foreach (var name in names)
        {
            var slug = Slug(name);
            try
            {
                if (!HasName(sinks, slug))
                    Pactl.Run("load-module", "module-null-sink", $"sink_name={slug}",
                        $"sink_properties=device.description=\"SoundSocket {name}\"");
                if (!HasName(sources, slug + "_mic"))
                    Pactl.Run("load-module", "module-remap-source", $"master={slug}.monitor", $"source_name={slug}_mic",
                        $"source_properties=device.description=\"SoundSocket {name} Mic\"");
            }
            catch (Exception e)
            {
                errors.Add($"Virtual device \"{name}\": {e.Message}");
            }
        }
        return errors;
    }

    public void RemoveVirtualDevice(string name)
    {
        var slug = Slug(name);
        // "pactl list short modules": id <tab> module name <tab> arguments
        foreach (var line in Pactl.Run("list", "short", "modules").Split('\n'))
        {
            var cols = line.Split('\t');
            if (cols.Length < 3) continue;
            if (cols[2].Contains($"sink_name={slug} ") || cols[2].EndsWith($"sink_name={slug}") ||
                cols[2].Contains($"source_name={slug}_mic"))
            {
                try { Pactl.Run("unload-module", cols[0]); } catch (Exception e) { Log.Warn(e.Message); }
            }
        }
    }

    private static bool HasName(string shortList, string name) =>
        shortList.Split('\n').Any(l => l.Split('\t') is { Length: > 1 } c && c[1] == name);

    public void Dispose() { }
}

internal static class Pactl
{
    public static string Run(params string[] args)
    {
        var psi = new ProcessStartInfo("pactl")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["LC_ALL"] = "C"; // English output so we can read it
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't run pactl.");
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } throw new TimeoutException("pactl didn't answer."); }
        var output = stdoutTask.Result;
        if (p.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"pactl failed ({p.ExitCode})" : err.Trim());
        return output;
    }

    public static string? DefaultSink() => TryGet("get-default-sink");
    public static string? DefaultSource() => TryGet("get-default-source");

    private static string? TryGet(string cmd)
    {
        try { var s = Run(cmd).Trim(); return s.Length > 0 ? s : null; }
        catch { return null; }
    }
}

[SupportedOSPlatform("linux")]
internal static class PulseNative
{
    public const int PA_STREAM_PLAYBACK = 1;
    public const int PA_STREAM_RECORD = 2;
    public const int PA_SAMPLE_FLOAT32LE = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct SampleSpec
    {
        public int format;
        public uint rate;
        public byte channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BufferAttr
    {
        public uint maxlength, tlength, prebuf, minreq, fragsize;
    }

    [DllImport("libpulse-simple.so.0")]
    public static extern IntPtr pa_simple_new(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? server,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int dir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dev,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string streamName,
        ref SampleSpec ss,
        IntPtr channelMap,
        ref BufferAttr attr,
        out int error);

    [DllImport("libpulse-simple.so.0")]
    public static extern unsafe int pa_simple_read(IntPtr s, void* data, nuint bytes, out int error);

    [DllImport("libpulse-simple.so.0")]
    public static extern unsafe int pa_simple_write(IntPtr s, void* data, nuint bytes, out int error);

    [DllImport("libpulse-simple.so.0")]
    public static extern void pa_simple_free(IntPtr s);

    [DllImport("libpulse.so.0")]
    private static extern IntPtr pa_strerror(int error);

    public static string Error(int code)
    {
        try { return Marshal.PtrToStringUTF8(pa_strerror(code)) ?? $"PulseAudio error {code}"; }
        catch { return $"PulseAudio error {code}"; }
    }

    public static IntPtr Open(int dir, string? device, string streamName, uint latencyMs)
    {
        var ss = new SampleSpec { format = PA_SAMPLE_FLOAT32LE, rate = AudioFormat.SampleRate, channels = AudioFormat.Channels };
        uint bytes = (uint)(AudioFormat.SampleRate * AudioFormat.Channels * 4 * latencyMs / 1000);
        var attr = new BufferAttr
        {
            maxlength = uint.MaxValue,
            tlength = dir == PA_STREAM_PLAYBACK ? bytes : uint.MaxValue,
            prebuf = uint.MaxValue,
            minreq = uint.MaxValue,
            fragsize = dir == PA_STREAM_RECORD ? bytes : uint.MaxValue,
        };
        IntPtr s;
        int err;
        try
        {
            s = pa_simple_new(null, "SoundSocket", dir, device, streamName, ref ss, IntPtr.Zero, ref attr, out err);
        }
        catch (DllNotFoundException)
        {
            throw new InvalidOperationException("libpulse isn't installed (package: libpulse0 / pulseaudio-libs).");
        }
        if (s == IntPtr.Zero) throw new InvalidOperationException(Error(err));
        return s;
    }
}

[SupportedOSPlatform("linux")]
internal sealed class PulseCaptureStream : IAudioStream
{
    private readonly string? _device;
    private readonly CaptureCallback _callback;
    private IntPtr _handle;
    private Thread? _thread;
    private volatile bool _run;

    public event Action<Exception>? Faulted;

    public PulseCaptureStream(string? device, CaptureCallback callback)
    {
        _device = device;
        _callback = callback;
    }

    public void Start()
    {
        _handle = PulseNative.Open(PulseNative.PA_STREAM_RECORD, _device, "SoundSocket input", 10);
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "SoundSocket capture", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private unsafe void Loop()
    {
        var buf = new float[480 * AudioFormat.Channels]; // 10 ms
        try
        {
            while (_run)
            {
                fixed (float* p = buf)
                {
                    if (PulseNative.pa_simple_read(_handle, p, (nuint)(buf.Length * 4), out int err) < 0)
                        throw new InvalidOperationException(PulseNative.Error(err));
                }
                _callback(buf);
            }
        }
        catch (Exception e)
        {
            if (_run) Faulted?.Invoke(e);
        }
    }

    public void Dispose()
    {
        _run = false;
        _thread?.Join(1000);
        if (_handle != IntPtr.Zero) { PulseNative.pa_simple_free(_handle); _handle = IntPtr.Zero; }
    }
}

[SupportedOSPlatform("linux")]
internal sealed class PulseRenderStream : IAudioStream
{
    private readonly string? _device;
    private readonly RenderCallback _callback;
    private IntPtr _handle;
    private Thread? _thread;
    private volatile bool _run;

    public event Action<Exception>? Faulted;

    public PulseRenderStream(string? device, RenderCallback callback)
    {
        _device = device;
        _callback = callback;
    }

    public void Start()
    {
        _handle = PulseNative.Open(PulseNative.PA_STREAM_PLAYBACK, _device, "SoundSocket output", 40);
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "SoundSocket output", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private unsafe void Loop()
    {
        var buf = new float[480 * AudioFormat.Channels]; // 10 ms
        try
        {
            while (_run)
            {
                _callback(buf);
                fixed (float* p = buf)
                {
                    // Blocks until there's room, which paces us to the device's clock.
                    if (PulseNative.pa_simple_write(_handle, p, (nuint)(buf.Length * 4), out int err) < 0)
                        throw new InvalidOperationException(PulseNative.Error(err));
                }
            }
        }
        catch (Exception e)
        {
            if (_run) Faulted?.Invoke(e);
        }
    }

    public void Dispose()
    {
        _run = false;
        _thread?.Join(1000);
        if (_handle != IntPtr.Zero) { PulseNative.pa_simple_free(_handle); _handle = IntPtr.Zero; }
    }
}
