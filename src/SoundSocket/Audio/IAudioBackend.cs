namespace SoundSocket.Audio;

/// <summary>The one format the whole engine uses. Every backend converts to/from this.</summary>
public static class AudioFormat
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
}

public enum SourceKind { Input, Loopback, App }

public sealed record DeviceInfo(string Id, string Name, bool IsDefault);

public sealed record AppInfo(string Id, string Name);

/// <summary>Gets interleaved stereo float samples at 48 kHz.</summary>
public delegate void CaptureCallback(ReadOnlySpan<float> interleaved);

/// <summary>Must fill the whole span with interleaved stereo float samples at 48 kHz.</summary>
public delegate void RenderCallback(Span<float> interleaved);

public interface IAudioStream : IDisposable
{
    /// <summary>Opens the device and starts audio. Throws if the device can't be opened.</summary>
    void Start();

    /// <summary>Raised (on the audio thread) if the stream dies, e.g. the device was unplugged.</summary>
    event Action<Exception>? Faulted;
}

public interface IAudioBackend : IDisposable
{
    string Name { get; }
    bool SupportsAppCapture { get; }
    bool SupportsVirtualDevices { get; }

    IReadOnlyList<DeviceInfo> GetInputs();
    IReadOnlyList<DeviceInfo> GetOutputs();
    IReadOnlyList<DeviceInfo> GetLoopbacks();
    IReadOnlyList<AppInfo> GetApps();

    /// <param name="id">Device id or app id. Null or "default" = system default device.</param>
    IAudioStream OpenCapture(SourceKind kind, string? id, CaptureCallback callback);

    /// <param name="deviceId">Null or "default" = system default output.</param>
    IAudioStream OpenRender(string? deviceId, RenderCallback callback);

    /// <summary>
    /// "Send to Discord mic": audio sent here comes out of a microphone that other apps can pick.
    /// Windows: the mic that has the SoundSocket plug-in. Linux: the "SoundSocket Discord Mic".
    /// </summary>
    IAudioStream OpenMicSend(string? deviceId, RenderCallback callback);

    /// <summary>Makes sure each virtual device exists (Linux). Returns errors, if any.</summary>
    IReadOnlyList<string> EnsureVirtualDevices(IEnumerable<string> names);
    void RemoveVirtualDevice(string name);
}

public static class BackendFactory
{
    public static IAudioBackend Create()
    {
        if (OperatingSystem.IsWindows()) return new Windows.WasapiBackend();
        if (OperatingSystem.IsLinux()) return new Linux.PulseBackend();
        return new NullBackend();
    }

    public static bool IsDefault(string? id) => string.IsNullOrEmpty(id) || id == "default";
}

/// <summary>Used on systems we don't support yet, so the app still opens.</summary>
public sealed class NullBackend : IAudioBackend
{
    public string Name => "None (unsupported system)";
    public bool SupportsAppCapture => false;
    public bool SupportsVirtualDevices => false;
    public IReadOnlyList<DeviceInfo> GetInputs() => [];
    public IReadOnlyList<DeviceInfo> GetOutputs() => [];
    public IReadOnlyList<DeviceInfo> GetLoopbacks() => [];
    public IReadOnlyList<AppInfo> GetApps() => [];
    public IAudioStream OpenCapture(SourceKind kind, string? id, CaptureCallback callback) =>
        throw new PlatformNotSupportedException("This system isn't supported yet.");
    public IAudioStream OpenRender(string? deviceId, RenderCallback callback) =>
        throw new PlatformNotSupportedException("This system isn't supported yet.");
    public IAudioStream OpenMicSend(string? deviceId, RenderCallback callback) =>
        throw new PlatformNotSupportedException("This system isn't supported yet.");
    public IReadOnlyList<string> EnsureVirtualDevices(IEnumerable<string> names) => [];
    public void RemoveVirtualDevice(string name) { }
    public void Dispose() { }
}
