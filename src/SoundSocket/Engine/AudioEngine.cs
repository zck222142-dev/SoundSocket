using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SoundSocket.Audio;
using SoundSocket.Dsp;
using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Engine;

/// <summary>Peak level since the last read.</summary>
internal sealed class Meter
{
    private float _peak;

    public void Feed(ReadOnlySpan<float> x)
    {
        float p = _peak;
        foreach (var v in x)
        {
            float a = Math.Abs(v);
            if (a > p) p = a;
        }
        _peak = p;
    }

    public float Take()
    {
        float p = _peak;
        _peak = 0;
        return p;
    }
}

/// <summary>
/// One wire from a source to a sink. Has its own buffer because the source and the sink
/// run on different devices (different clocks).
/// </summary>
internal sealed class LinkRt
{
    // Keep about 30 ms queued. If the buffer drifts too full (output device slower than input)
    // we skip ahead; if it runs dry we wait until it's refilled.
    private const int TargetSamples = AudioFormat.SampleRate * AudioFormat.Channels * 30 / 1000;

    public readonly string Id;
    public readonly RingBuffer Buffer = new(AudioFormat.SampleRate * AudioFormat.Channels / 2); // ~0.7 s
    public volatile float Gain = 1;
    public volatile bool Muted;
    private bool _primed;

    public LinkRt(string id) => Id = id;

    /// <summary>Called by the sink's thread. Adds this link's audio into the mix.</summary>
    public void MixInto(Span<float> mix, float[] scratch)
    {
        int need = mix.Length;
        int avail = Buffer.Count;

        if (!_primed)
        {
            if (avail < TargetSamples + need) return; // still filling up
            _primed = true;
        }

        int max = TargetSamples * 3 + need;
        if (avail > max)
        {
            int skip = avail - (TargetSamples + need);
            skip -= skip % AudioFormat.Channels;
            Buffer.Skip(skip);
        }

        var tmp = scratch.AsSpan(0, need);
        int got = Buffer.Read(tmp);
        if (got < need) _primed = false; // ran dry: refill before playing again

        float g = Muted ? 0f : Gain;
        if (g == 0f) return;
        for (int i = 0; i < got; i++) mix[i] += tmp[i] * g;
    }
}

internal sealed class SourceRt
{
    public readonly NodeConfig Node;
    public readonly FxChain Fx = new();
    public readonly Meter Meter = new();
    public LinkRt[] Links = [];
    public IAudioStream? Stream;
    public volatile float Gain = 1;
    public volatile bool Muted;
    private float[] _work = new float[8192];

    public SourceRt(NodeConfig node) => Node = node;

    public void OnData(ReadOnlySpan<float> data)
    {
        if (_work.Length < data.Length) _work = new float[data.Length * 2];
        var w = _work.AsSpan(0, data.Length);
        data.CopyTo(w);

        Fx.Process(w);
        float g = Muted ? 0f : Gain;
        if (g != 1f) for (int i = 0; i < w.Length; i++) w[i] *= g;
        Meter.Feed(w);

        var links = Links;
        for (int i = 0; i < links.Length; i++) links[i].Buffer.Write(w);
    }
}

internal sealed class SinkRt
{
    public readonly NodeConfig Node;
    public readonly FxChain Fx = new();
    public readonly Meter Meter = new();
    public LinkRt[] Links = [];
    public IAudioStream? Stream;
    public volatile float Gain = 1;
    public volatile bool Muted;
    private float[] _scratch = new float[8192];

    public SinkRt(NodeConfig node) => Node = node;

    public void Fill(Span<float> output)
    {
        output.Clear();
        if (_scratch.Length < output.Length) _scratch = new float[output.Length * 2];

        var links = Links;
        for (int i = 0; i < links.Length; i++) links[i].MixInto(output, _scratch);

        Fx.Process(output);
        float g = Muted ? 0f : Gain;
        if (g != 1f) for (int i = 0; i < output.Length; i++) output[i] *= g;
        Meter.Feed(output);
    }
}

/// <summary>A "device" that writes to .wav files. Paces itself with a clock.</summary>
internal sealed class RecorderStream : IAudioStream
{
    private readonly RenderCallback _callback;
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _run;
    private WavWriter? _wav;

    public event Action<Exception>? Faulted;

    public RecorderStream(RenderCallback callback) => _callback = callback;

    public bool IsRecording { get { lock (_lock) return _wav != null; } }

    public void Start()
    {
        _run = true;
        _thread = new Thread(Pump) { IsBackground = true, Name = "SoundSocket recorder" };
        _thread.Start();
    }

    public void StartRecording(string path)
    {
        lock (_lock) _wav ??= new WavWriter(path, AudioFormat.SampleRate, AudioFormat.Channels);
    }

    public void StopRecording()
    {
        lock (_lock)
        {
            _wav?.Dispose();
            _wav = null;
        }
    }

    private void Pump()
    {
        const int chunkFrames = 480; // 10 ms
        var buf = new float[chunkFrames * AudioFormat.Channels];
        var clock = Stopwatch.StartNew();
        long framesDone = 0;
        try
        {
            while (_run)
            {
                Thread.Sleep(5);
                long due = (long)(clock.Elapsed.TotalSeconds * AudioFormat.SampleRate) - framesDone;
                // If the PC stalled for a long time, don't try to catch up more than 1 second.
                if (due > AudioFormat.SampleRate) { framesDone += due - AudioFormat.SampleRate; due = AudioFormat.SampleRate; }
                while (due >= chunkFrames && _run)
                {
                    _callback(buf);
                    lock (_lock) _wav?.Write(buf);
                    framesDone += chunkFrames;
                    due -= chunkFrames;
                }
            }
        }
        catch (Exception e)
        {
            StopRecording();
            Faulted?.Invoke(e);
        }
    }

    public void Dispose()
    {
        _run = false;
        _thread?.Join(1000);
        StopRecording();
    }
}

/// <summary>
/// The audio engine. Turns the saved graph into live audio streams.
/// Changing volumes/effects is instant; changing wires or devices rebuilds the engine.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const string MonitorSinkId = "__monitor";

    private readonly IAudioBackend _backend;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, string> _nodeErrors = new();
    private List<SourceRt> _sources = [];
    private List<SinkRt> _sinks = [];
    private Dictionary<string, LinkRt> _links = [];
    private Dictionary<string, LinkRt> _monitorLinks = [];
    private string _topology = "";
    private string _recordingsDir = AppPaths.DefaultRecordingsDir;
    private int _restartPending;

    public AudioEngine(IAudioBackend backend) => _backend = backend;

    public bool Running { get; private set; }
    public bool IsRecording { get; private set; }
    public List<string> CurrentRecordings { get; } = [];
    public IReadOnlyDictionary<string, string> NodeErrors => _nodeErrors;

    /// <summary>Raised when a device stops working. The app should restart the engine.</summary>
    public event Action? RestartRequested;

    public void Start(AppSettings s)
    {
        lock (_lock)
        {
            StopLocked();
            BuildLocked(s);
        }
    }

    public void Stop()
    {
        lock (_lock) StopLocked();
    }

    /// <summary>Applies new settings, rebuilding only if wires/devices changed.</summary>
    public void Apply(AppSettings s)
    {
        lock (_lock)
        {
            if (!Running || Topology(s) != _topology)
            {
                StopLocked();
                BuildLocked(s);
            }
            else
            {
                UpdateLiveLocked(s);
            }
        }
    }

    /// <summary>Starts or stops every Recorder node. Returns the files being written.</summary>
    public IReadOnlyList<string> SetRecording(bool on)
    {
        lock (_lock)
        {
            IsRecording = on;
            if (on) StartRecordingLocked();
            else StopRecordingLocked();
            return CurrentRecordings.ToList();
        }
    }

    public bool HasRecorder
    {
        get { lock (_lock) return _sinks.Any(s => s.Stream is RecorderStream); }
    }

    public Dictionary<string, float> ReadMeters()
    {
        var d = new Dictionary<string, float>();
        lock (_lock)
        {
            foreach (var s in _sources) d[s.Node.Id] = s.Meter.Take();
            foreach (var s in _sinks) if (s.Node.Id != MonitorSinkId) d[s.Node.Id] = s.Meter.Take();
        }
        return d;
    }

    internal static string Topology(AppSettings s)
    {
        static string Dev(string? id) => BackendFactory.IsDefault(id) ? "default" : id!;
        var parts = new List<string>();
        foreach (var n in s.Graph.Nodes.OrderBy(n => n.Id, StringComparer.Ordinal))
            parts.Add($"n:{n.Id}|{n.Type}|{Dev(n.DeviceId)}");
        foreach (var l in s.Graph.Links.OrderBy(l => l.Id, StringComparer.Ordinal))
            parts.Add($"l:{l.Id}|{l.From}>{l.To}");
        parts.Add($"m:{s.MonitorEnabled}|{Dev(s.MonitorDeviceId)}");
        parts.Add($"r:{s.RecordingsFolder}");
        return string.Join("\n", parts);
    }

    private void BuildLocked(AppSettings s)
    {
        _nodeErrors.Clear();
        _recordingsDir = string.IsNullOrWhiteSpace(s.RecordingsFolder) ? AppPaths.DefaultRecordingsDir : s.RecordingsFolder!;

        var sources = new Dictionary<string, SourceRt>();
        var sinks = new Dictionary<string, SinkRt>();
        foreach (var n in s.Graph.Nodes)
        {
            if (NodeTypes.IsSource(n.Type)) sources[n.Id] = new SourceRt(n);
            else if (NodeTypes.IsSink(n.Type)) sinks[n.Id] = new SinkRt(n);
        }

        var srcLinks = sources.Keys.ToDictionary(k => k, _ => new List<LinkRt>());
        var sinkLinks = sinks.Keys.ToDictionary(k => k, _ => new List<LinkRt>());
        _links = [];
        foreach (var l in s.Graph.Links)
        {
            if (!sources.ContainsKey(l.From) || !sinks.ContainsKey(l.To)) continue;
            var lr = new LinkRt(l.Id);
            srcLinks[l.From].Add(lr);
            sinkLinks[l.To].Add(lr);
            _links[l.Id] = lr;
        }

        // Optional monitoring: a hidden output with a (muted unless "Monitor" is on) wire from every source.
        _monitorLinks = [];
        if (s.MonitorEnabled && sources.Count > 0)
        {
            var mon = new SinkRt(new NodeConfig { Id = MonitorSinkId, Type = NodeTypes.Output, DeviceId = s.MonitorDeviceId, Name = "Monitor" });
            sinks[MonitorSinkId] = mon;
            sinkLinks[MonitorSinkId] = [];
            foreach (var src in sources.Values)
            {
                var lr = new LinkRt("mon:" + src.Node.Id);
                srcLinks[src.Node.Id].Add(lr);
                sinkLinks[MonitorSinkId].Add(lr);
                _monitorLinks[src.Node.Id] = lr;
            }
        }

        foreach (var (id, src) in sources) src.Links = srcLinks[id].ToArray();
        foreach (var (id, sink) in sinks) sink.Links = sinkLinks[id].ToArray();
        _sources = sources.Values.ToList();
        _sinks = sinks.Values.ToList();
        UpdateLiveLocked(s);

        // Open outputs first so nothing is lost, then the inputs.
        foreach (var sink in _sinks)
        {
            var id = sink.Node.Id;
            IAudioStream? stream = null;
            try
            {
                stream = sink.Node.Type == NodeTypes.Recorder
                    ? new RecorderStream(sink.Fill)
                    : _backend.OpenRender(sink.Node.DeviceId, sink.Fill);
                stream.Faulted += e => OnFault(id, e);
                stream.Start();
                sink.Stream = stream;
            }
            catch (Exception e)
            {
                stream?.Dispose();
                SetError(id, e);
            }
        }

        foreach (var src in _sources)
        {
            var id = src.Node.Id;
            var kind = src.Node.Type switch
            {
                NodeTypes.Loopback => SourceKind.Loopback,
                NodeTypes.App => SourceKind.App,
                _ => SourceKind.Input,
            };
            if (kind == SourceKind.App && string.IsNullOrEmpty(src.Node.DeviceId))
            {
                _nodeErrors[id] = "Pick an app.";
                continue;
            }
            IAudioStream? stream = null;
            try
            {
                stream = _backend.OpenCapture(kind, src.Node.DeviceId, src.OnData);
                stream.Faulted += e => OnFault(id, e);
                stream.Start();
                src.Stream = stream;
            }
            catch (Exception e)
            {
                stream?.Dispose();
                SetError(id, e);
            }
        }

        _topology = Topology(s);
        Running = true;
        if (IsRecording) StartRecordingLocked();
        Log.Info($"Engine started: {_sources.Count} sources, {_sinks.Count} outputs, {_links.Count} wires, {_nodeErrors.Count} problems.");
    }

    private void UpdateLiveLocked(AppSettings s)
    {
        var nodes = s.Graph.Nodes.ToDictionary(n => n.Id);
        foreach (var src in _sources)
        {
            if (!nodes.TryGetValue(src.Node.Id, out var n)) continue;
            src.Gain = Db.ToGain(n.GainDb);
            src.Muted = n.Muted;
            src.Fx.Update(n.Fx);
            if (_monitorLinks.TryGetValue(n.Id, out var mon)) mon.Muted = !n.Monitor;
        }
        foreach (var sink in _sinks)
        {
            if (!nodes.TryGetValue(sink.Node.Id, out var n)) continue;
            sink.Gain = Db.ToGain(n.GainDb);
            sink.Muted = n.Muted;
            sink.Fx.Update(n.Fx);
        }
        foreach (var l in s.Graph.Links)
        {
            if (!_links.TryGetValue(l.Id, out var lr)) continue;
            lr.Gain = Db.ToGain(l.GainDb);
            lr.Muted = l.Muted;
        }
    }

    private void StartRecordingLocked()
    {
        foreach (var sink in _sinks)
        {
            if (sink.Stream is not RecorderStream rec || rec.IsRecording) continue;
            try
            {
                Directory.CreateDirectory(_recordingsDir);
                var name = string.IsNullOrWhiteSpace(sink.Node.Name) ? "Recording" : sink.Node.Name;
                foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
                var path = Path.Combine(_recordingsDir, $"{name} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.wav");
                rec.StartRecording(path);
                CurrentRecordings.Add(path);
                Log.Info($"Recording to {path}");
            }
            catch (Exception e)
            {
                SetError(sink.Node.Id, e);
            }
        }
    }

    private void StopRecordingLocked()
    {
        foreach (var sink in _sinks)
            if (sink.Stream is RecorderStream rec) rec.StopRecording();
        CurrentRecordings.Clear();
    }

    private void StopLocked()
    {
        foreach (var s in _sources) { try { s.Stream?.Dispose(); } catch { } s.Stream = null; }
        foreach (var s in _sinks) { try { s.Stream?.Dispose(); } catch { } s.Stream = null; }
        _sources = [];
        _sinks = [];
        _links = [];
        _monitorLinks = [];
        CurrentRecordings.Clear();
        Running = false;
        _topology = "";
    }

    private void SetError(string nodeId, Exception e)
    {
        var msg = FriendlyError(e);
        _nodeErrors[nodeId] = msg;
        Log.Warn($"Node {nodeId}: {msg} ({e.GetType().Name}: {e.Message})");
    }

    private void OnFault(string nodeId, Exception e)
    {
        SetError(nodeId, e);
        // Restart once, a moment later, so a replugged device is picked up.
        if (Interlocked.Exchange(ref _restartPending, 1) == 1) return;
        Task.Delay(2000).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _restartPending, 0);
            RestartRequested?.Invoke();
        });
    }

    public static string FriendlyError(Exception e)
    {
        if (e is COMException ce)
        {
            return (uint)ce.HResult switch
            {
                0x88890004 => "Device was unplugged or changed.",
                0x80070490 => "Device not found. Is it plugged in?",
                0x8889000A => "Another app is using this device in exclusive mode.",
                0x80070005 => "Access denied. Check Windows privacy settings for microphone access.",
                0x8889000F => "Windows audio service isn't running.",
                _ => $"Audio error 0x{ce.HResult:X8}.",
            };
        }
        return e.Message;
    }

    public void Dispose() => Stop();
}
