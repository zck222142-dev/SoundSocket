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

/// <summary>Something audio can be pushed into.</summary>
internal interface IPushTarget
{
    /// <summary>Receives a block of audio. Must not change the block (it may be shared).</summary>
    void Push(ReadOnlySpan<float> block);
}

/// <summary>A wire. Its volume/mute can change live; changes fade over one block so they don't click.</summary>
internal abstract class EdgeRt
{
    public readonly string Id;
    public volatile float Gain = 1;
    public volatile bool Muted;
    private float _cur = float.NaN;
    protected EdgeRt(string id) => Id = id;

    /// <summary>The gain for this block: (start, end). Equal when nothing is changing.</summary>
    protected (float From, float To) NextGain()
    {
        float target = Muted ? 0f : Gain;
        float from = float.IsNaN(_cur) ? target : _cur;
        _cur = target;
        return (from, target);
    }

    /// <summary>dst (+)= src × a gain going from→to across the block.</summary>
    protected static void Ramp(ReadOnlySpan<float> src, Span<float> dst, float from, float to, bool add)
    {
        int frames = src.Length / AudioFormat.Channels;
        float step = frames > 0 ? (to - from) / frames : 0;
        float g = from;
        for (int i = 0; i + 1 < src.Length; i += 2)
        {
            g += step;
            if (add) { dst[i] += src[i] * g; dst[i + 1] += src[i + 1] * g; }
            else { dst[i] = src[i] * g; dst[i + 1] = src[i + 1] * g; }
        }
    }
}

/// <summary>
/// A wire into something with its own clock (an output device, a recorder, or a pedal that mixes
/// several wires). Has a buffer because the two sides run on different clocks.
/// </summary>
internal sealed class LinkRt : EdgeRt, IPushTarget
{
    // Keep about 30 ms queued. If the buffer drifts too full (output device slower than input)
    // we skip ahead; if it runs dry we wait until it's refilled.
    private const int TargetSamples = AudioFormat.SampleRate * AudioFormat.Channels * 30 / 1000;

    public readonly RingBuffer Buffer = new(AudioFormat.SampleRate * AudioFormat.Channels / 2); // ~0.7 s
    private bool _primed;

    public LinkRt(string id) : base(id) { }

    public void Push(ReadOnlySpan<float> block) => Buffer.Write(block);

    /// <summary>Called by the receiving side's thread. Adds this wire's audio into the mix.</summary>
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

        var (from, to) = NextGain();
        if (from == 0f && to == 0f) return;
        if (from == to) { for (int i = 0; i < got; i++) mix[i] += tmp[i] * to; return; }
        Ramp(tmp[..got], mix, from, to, add: true);
    }
}

/// <summary>A wire into a pedal that has only this one wire coming in: no buffer, runs right away.</summary>
internal sealed class InlineEdge : EdgeRt, IPushTarget
{
    private readonly EffectRt _target;
    private float[] _tmp = new float[8192];

    public InlineEdge(string id, EffectRt target) : base(id) => _target = target;

    public void Push(ReadOnlySpan<float> block)
    {
        var (from, to) = NextGain();
        if (from == 1f && to == 1f) { _target.Push(block); return; }
        if (_tmp.Length < block.Length) _tmp = new float[block.Length * 2];
        var t = _tmp.AsSpan(0, block.Length);
        if (from == to) for (int i = 0; i < t.Length; i++) t[i] = block[i] * to;
        else Ramp(block, t, from, to, add: false);
        _target.Push(t);
    }
}

internal sealed class SourceRt
{
    public readonly NodeConfig Node;
    public readonly Meter Meter = new();
    public IPushTarget[] Outputs = [];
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

        float g = Muted ? 0f : Gain;
        if (g != 1f) for (int i = 0; i < w.Length; i++) w[i] *= g;
        Meter.Feed(w);

        var outs = Outputs;
        for (int i = 0; i < outs.Length; i++) outs[i].Push(w);
    }
}

/// <summary>An effect pedal node.</summary>
internal sealed class EffectRt : IPushTarget
{
    public readonly NodeConfig Node;
    public readonly PedalProcessor Pedal;
    public readonly Meter Meter = new();
    public IPushTarget[] Outputs = [];
    public volatile bool Bypass;

    // Only for clocked pedals (2+ wires in, or a Ducker): they mix their inputs on their own clock.
    public LinkRt[] Inputs = [];
    public LinkRt[] SideInputs = []; // Ducker trigger socket
    public IAudioStream? Pump;

    private float[] _work = new float[8192];
    private float[] _scratch = new float[8192];
    private float[] _side = new float[8192];

    public EffectRt(NodeConfig node)
    {
        Node = node;
        Pedal = new PedalProcessor(node.Type);
    }

    public void Push(ReadOnlySpan<float> block)
    {
        if (_work.Length < block.Length) _work = new float[block.Length * 2];
        var w = _work.AsSpan(0, block.Length);
        block.CopyTo(w);
        if (!Bypass) Pedal.Process(w);
        Meter.Feed(w);
        var outs = Outputs;
        for (int i = 0; i < outs.Length; i++) outs[i].Push(w);
    }

    /// <summary>Clock tick for mixing pedals: mix all wires in, then process.</summary>
    public void PumpFill(Span<float> buf)
    {
        buf.Clear();
        if (_scratch.Length < buf.Length) _scratch = new float[buf.Length * 2];
        var inputs = Inputs;
        for (int i = 0; i < inputs.Length; i++) inputs[i].MixInto(buf, _scratch);

        var sides = SideInputs;
        if (_side.Length < buf.Length) _side = new float[buf.Length * 2];
        var side = _side.AsSpan(0, buf.Length);
        side.Clear();
        for (int i = 0; i < sides.Length; i++) sides[i].MixInto(side, _scratch);
        Pedal.SetSidechain(side);

        Push(buf);
    }
}

internal sealed class SinkRt
{
    public readonly NodeConfig Node;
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

        float g = Muted ? 0f : Gain;
        if (g != 1f) for (int i = 0; i < output.Length; i++) output[i] *= g;
        Meter.Feed(output);
    }
}

/// <summary>
/// A "device" driven by a clock instead of hardware. Used by Recorder nodes (which also write
/// .wav files) and by pedals that mix several wires.
/// </summary>
internal sealed class ClockedStream : IAudioStream
{
    private readonly RenderCallback _callback;
    private readonly string _name;
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _run;
    private WavWriter? _wav;

    public event Action<Exception>? Faulted;

    public ClockedStream(RenderCallback callback, string name)
    {
        _callback = callback;
        _name = name;
    }

    public bool IsRecording { get { lock (_lock) return _wav != null; } }

    /// <summary>Instant replay nodes: the audio also goes into this memory buffer.</summary>
    public ReplayBuffer? Replay { get; init; }

    public void Start()
    {
        _run = true;
        _thread = new Thread(Pump) { IsBackground = true, Name = _name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private string? _path;
    private int _part;

    public void StartRecording(string path)
    {
        lock (_lock)
        {
            if (_wav != null) return;
            _path = path;
            _part = 1;
            _wav = new WavWriter(path, AudioFormat.SampleRate, AudioFormat.Channels);
        }
    }

    /// <summary>Very long recordings: continue in "name (part 2).wav" before the 4 GB WAV limit.</summary>
    private void RollOverIfFull()
    {
        if (_wav == null || _path == null || _wav.DataBytes < WavWriter.MaxDataBytes) return;
        _wav.Dispose();
        _part++;
        var next = Path.Combine(Path.GetDirectoryName(_path)!, $"{Path.GetFileNameWithoutExtension(_path)} (part {_part}).wav");
        _wav = new WavWriter(next, AudioFormat.SampleRate, AudioFormat.Channels);
        Log.Info($"Recording continues in {next}");
    }

    public void StopRecording()
    {
        lock (_lock)
        {
            _wav?.Dispose();
            _wav = null;
        }
    }

    /// <summary>An open recording, passed from an old recorder to its rebuilt one so the file carries on.</summary>
    internal sealed record OpenRecording(WavWriter Wav, string Path, int Part);

    /// <summary>Takes the open recording file away (without closing it). Null when not recording.</summary>
    internal OpenRecording? Detach()
    {
        lock (_lock)
        {
            if (_wav == null || _path == null) return null;
            var r = new OpenRecording(_wav, _path, _part);
            _wav = null;
            return r;
        }
    }

    /// <summary>Carries on writing a recording that an earlier recorder started.</summary>
    internal void Attach(OpenRecording r)
    {
        lock (_lock)
        {
            _wav?.Dispose();
            _wav = r.Wav; _path = r.Path; _part = r.Part;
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
                Thread.Sleep(2);
                long due = (long)(clock.Elapsed.TotalSeconds * AudioFormat.SampleRate) - framesDone;
                // If the PC stalled for a long time, don't try to catch up more than 1 second.
                if (due > AudioFormat.SampleRate) { framesDone += due - AudioFormat.SampleRate; due = AudioFormat.SampleRate; }
                while (due >= chunkFrames && _run)
                {
                    _callback(buf);
                    Replay?.Write(buf);
                    lock (_lock) { _wav?.Write(buf); RollOverIfFull(); }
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
/// The audio engine. Turns the saved graph into live audio.
/// Changing volumes/effect settings is instant; changing wires or devices rebuilds the engine.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const string MonitorSinkId = "__monitor";

    private readonly IAudioBackend _backend;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, string> _nodeErrors = new();
    private List<SourceRt> _sources = [];
    private List<EffectRt> _effects = [];
    private List<SinkRt> _sinks = [];
    private Dictionary<string, EdgeRt> _edges = [];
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
            StopLocked(handOver: true);
            BuildLocked(s);
        }
    }

    public void Stop()
    {
        lock (_lock) { StopLocked(); CloseCarried(); }
    }

    private void CloseCarried()
    {
        foreach (var r in _carry.Values) try { r.Wav.Dispose(); } catch { }
        _carry.Clear();
    }

    /// <summary>Applies new settings, rebuilding only if wires/devices changed.</summary>
    public void Apply(AppSettings s)
    {
        lock (_lock)
        {
            if (!Running || Topology(s) != _topology)
            {
                StopLocked(handOver: true);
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

    /// <summary>Plays a clip on a Soundboard node. False if that node isn't running.</summary>
    public bool PlayClip(string nodeId, string clipId, float[] data, float gain)
    {
        lock (_lock)
        {
            var src = _sources.FirstOrDefault(s => s.Node.Id == nodeId);
            if (src?.Stream is not SoundboardStream sb) return false;
            sb.Play(clipId, data, gain);
            return true;
        }
    }

    public void StopClips(string nodeId)
    {
        lock (_lock)
            if (_sources.FirstOrDefault(s => s.Node.Id == nodeId)?.Stream is SoundboardStream sb) sb.StopAll();
    }

    public bool HasRecorder
    {
        get { lock (_lock) return _sinks.Any(s => s.Node.Type == NodeTypes.Recorder && s.Stream != null); }
    }

    public Dictionary<string, float> ReadMeters()
    {
        var d = new Dictionary<string, float>();
        lock (_lock)
        {
            foreach (var s in _sources) d[s.Node.Id] = s.Meter.Take();
            foreach (var e in _effects) d[e.Node.Id] = e.Meter.Take();
            foreach (var s in _sinks) if (s.Node.Id != MonitorSinkId) d[s.Node.Id] = s.Meter.Take();
        }
        return d;
    }

    /// <summary>Pictures for every spectrum analyzer pedal (node id → dB per band).</summary>
    public Dictionary<string, float[]> ReadSpectra()
    {
        var d = new Dictionary<string, float[]>();
        List<EffectRt> fx;
        lock (_lock) fx = _effects.Where(e => e.Node.Type == NodeTypes.Spectrum).ToList();
        foreach (var e in fx)
            if (e.Pedal.ReadSpectrum() is { } bands) d[e.Node.Id] = bands;
        return d;
    }

    /// <summary>EQ editor: frequencies before/after one EQ pedal and its bands' current gains.</summary>
    public (float[] Before, float[] After, double[] Gains)? ReadEqView(string nodeId, int bands)
    {
        EffectRt? fx;
        lock (_lock) fx = _effects.FirstOrDefault(e => e.Node.Id == nodeId);
        return fx?.Pedal.ReadEqView(bands);
    }

    /// <summary>Expert compressor/gate view: live level of one pedal.</summary>
    public object? ReadPedalMeter(string nodeId)
    {
        EffectRt? fx;
        lock (_lock) fx = _effects.FirstOrDefault(e => e.Node.Id == nodeId);
        return fx?.Pedal.ReadMeter();
    }

    internal static string Topology(AppSettings s)
    {
        static string Dev(string? id) => BackendFactory.IsDefault(id) ? "default" : id!;
        var parts = new List<string>();
        foreach (var n in s.Graph.Nodes.Where(n => !NodeTypes.IsDecoration(n.Type)).OrderBy(n => n.Id, StringComparer.Ordinal))
            parts.Add($"n:{n.Id}|{n.Type}|{(NodeTypes.IsEffect(n.Type) ? "" : Dev(n.DeviceId))}");
        foreach (var l in s.Graph.Links.OrderBy(l => l.Id, StringComparer.Ordinal))
            parts.Add($"l:{l.Id}|{l.From}>{l.To}|{l.ToPort}");
        parts.Add($"m:{s.MonitorEnabled}|{Dev(s.MonitorDeviceId)}");
        parts.Add($"r:{s.RecordingsFolder}");
        return string.Join("\n", parts);
    }

    private void BuildLocked(AppSettings s)
    {
        _nodeErrors.Clear();
        _recordingsDir = string.IsNullOrWhiteSpace(s.RecordingsFolder) ? AppPaths.DefaultRecordingsDir : s.RecordingsFolder!;
        // Free the memory of replay nodes that were deleted.
        var replayIds = s.Graph.Nodes.Where(n => n.Type == NodeTypes.Replay).Select(n => n.Id).ToHashSet();
        foreach (var gone in _replays.Keys.Where(k => !replayIds.Contains(k)).ToList()) _replays.Remove(gone);
        foreach (var gone in _takes.Keys.Where(k => !replayIds.Contains(k)).ToList()) _takes.Remove(gone);

        var sources = new Dictionary<string, SourceRt>();
        var effects = new Dictionary<string, EffectRt>();
        var sinks = new Dictionary<string, SinkRt>();
        foreach (var n in s.Graph.Nodes)
        {
            if (NodeTypes.IsSource(n.Type)) sources[n.Id] = new SourceRt(n);
            else if (NodeTypes.IsEffect(n.Type)) effects[n.Id] = new EffectRt(n);
            else if (NodeTypes.IsSink(n.Type)) sinks[n.Id] = new SinkRt(n);
            // An Instant replay is both: it records what comes in, and plays back grabbed takes out of its socket.
            if (n.Type == NodeTypes.Replay) sources[n.Id] = new SourceRt(n);
        }

        // Pedals with 2+ wires in mix them on their own clock ("mixing pedals").
        // A Ducker always does, because its trigger comes from a different source.
        // Rack wires (logic into a pedal's Mute, Bypass or Level) don't carry sound, so they don't make a mixing pedal.
        var rackIds = s.Graph.Nodes.Where(n => NodeTypes.IsRack(n.Type)).Select(n => n.Id).ToHashSet();
        var wiresIn = s.Graph.Links.Where(l => !rackIds.Contains(l.From)).GroupBy(l => l.To).ToDictionary(g => g.Key, g => g.Count());
        bool IsMixing(string id) =>
            (effects.TryGetValue(id, out var e) && NodeTypes.HasSideInput(e.Node.Type))
            || (wiresIn.TryGetValue(id, out var c) && c >= 2);

        var outputs = new Dictionary<string, List<IPushTarget>>();
        foreach (var id in sources.Keys.Concat(effects.Keys)) outputs[id] = [];
        var sinkLinks = sinks.Keys.ToDictionary(k => k, _ => new List<LinkRt>());
        var mixInputs = effects.Keys.ToDictionary(k => k, _ => new List<LinkRt>());
        var sideInputs = effects.Keys.ToDictionary(k => k, _ => new List<LinkRt>());
        _edges = [];

        foreach (var l in s.Graph.Links)
        {
            if (!outputs.TryGetValue(l.From, out var outList)) continue;
            if (sinks.ContainsKey(l.To))
            {
                var lr = new LinkRt(l.Id);
                outList.Add(lr);
                sinkLinks[l.To].Add(lr);
                _edges[l.Id] = lr;
            }
            else if (effects.TryGetValue(l.To, out var fx))
            {
                if (IsMixing(l.To))
                {
                    var lr = new LinkRt(l.Id);
                    outList.Add(lr);
                    (l.ToPort == Ports.Side ? sideInputs : mixInputs)[l.To].Add(lr);
                    _edges[l.Id] = lr;
                }
                else
                {
                    var e = new InlineEdge(l.Id, fx);
                    outList.Add(e);
                    _edges[l.Id] = e;
                }
            }
        }

        // Optional monitoring: a hidden output with a wire (muted unless "Monitor" is on)
        // from every source and pedal, so you can hear any point in the chain.
        _monitorLinks = [];
        if (s.MonitorEnabled && outputs.Count > 0)
        {
            var mon = new SinkRt(new NodeConfig { Id = MonitorSinkId, Type = NodeTypes.Output, DeviceId = s.MonitorDeviceId, Name = "Monitor" });
            sinks[MonitorSinkId] = mon;
            sinkLinks[MonitorSinkId] = [];
            foreach (var id in outputs.Keys)
            {
                var lr = new LinkRt("mon:" + id);
                outputs[id].Add(lr);
                sinkLinks[MonitorSinkId].Add(lr);
                _monitorLinks[id] = lr;
            }
        }

        foreach (var (id, src) in sources) src.Outputs = outputs[id].ToArray();
        foreach (var (id, fx) in effects)
        {
            fx.Outputs = outputs[id].ToArray();
            fx.Inputs = mixInputs[id].ToArray();
            fx.SideInputs = sideInputs[id].ToArray();
        }
        foreach (var (id, sink) in sinks) sink.Links = sinkLinks[id].ToArray();
        _sources = sources.Values.ToList();
        _effects = effects.Values.ToList();
        _sinks = sinks.Values.ToList();
        UpdateLiveLocked(s);

        // Open outputs first so nothing is lost, then mixing pedals, then the inputs.
        foreach (var sink in _sinks)
        {
            var id = sink.Node.Id;
            IAudioStream? stream = null;
            try
            {
                stream = sink.Node.Type switch
                {
                    NodeTypes.Recorder => new ClockedStream(sink.Fill, "SoundSocket recorder"),
                    NodeTypes.Replay => new ClockedStream(sink.Fill, "SoundSocket replay") { Replay = ReplayFor(sink.Node) },
                    NodeTypes.MicSend => _backend.OpenMicSend(sink.Node.DeviceId, sink.Fill),
                    _ => _backend.OpenRender(sink.Node.DeviceId, sink.Fill),
                };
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

        foreach (var fx in _effects.Where(f => f.Inputs.Length > 0 || f.SideInputs.Length > 0))
        {
            var pump = new ClockedStream(fx.PumpFill, "SoundSocket mixing pedal");
            var id = fx.Node.Id;
            pump.Faulted += e => OnFault(id, e);
            pump.Start();
            fx.Pump = pump;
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
                // A soundboard makes its own audio; everything else comes from a device.
                stream = src.Node.Type is NodeTypes.Soundboard or NodeTypes.Replay
                    ? new SoundboardStream(src.OnData)
                    : _backend.OpenCapture(kind, src.Node.DeviceId, src.OnData);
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
        CloseCarried(); // recorders that were deleted while recording: finish their files
        Log.Info($"Engine started: {_sources.Count} sources, {_effects.Count} pedals, {_sinks.Count} outputs, {_edges.Count} wires, {_nodeErrors.Count} problems.");
    }

    private void UpdateLiveLocked(AppSettings s)
    {
        var nodes = s.Graph.Nodes.ToDictionary(n => n.Id);
        foreach (var src in _sources)
        {
            if (!nodes.TryGetValue(src.Node.Id, out var n)) continue;
            src.Gain = Db.ToGain(n.GainDb);
            src.Muted = n.Muted;
        }
        foreach (var fx in _effects)
        {
            if (!nodes.TryGetValue(fx.Node.Id, out var n)) continue;
            fx.Pedal.Update(n.Fx);
            // A Switch or Slider *is* the on/off control: "bypassing" it would let sound through
            // whatever its button says (with nothing on the pedal showing why), so it can't be bypassed.
            fx.Bypass = n.Bypass && n.Type is not (NodeTypes.Switch or NodeTypes.Fader);
        }
        foreach (var sink in _sinks)
        {
            // "Mute all" silences everything you hear or send out, but recordings keep going.
            bool muteAll = s.MuteAll && sink.Node.Type is not (NodeTypes.Recorder or NodeTypes.Replay);
            if (sink.Node.Id == MonitorSinkId) { sink.Muted = muteAll; continue; }
            if (!nodes.TryGetValue(sink.Node.Id, out var n)) continue;
            // On an Instant replay, volume and mute are for what it plays back (its source side).
            // Recording into it always happens at full level, so muting playback never loses the replay.
            bool replay = n.Type == NodeTypes.Replay;
            sink.Gain = replay ? 1f : Db.ToGain(n.GainDb);
            sink.Muted = !replay && (n.Muted || muteAll);
            if (n.Type == NodeTypes.Replay && _replays.TryGetValue(n.Id, out var rb)) rb.Resize(n.Fx.Replay.Seconds);
        }
        foreach (var (id, mon) in _monitorLinks)
            mon.Muted = !(nodes.TryGetValue(id, out var n) && n.Monitor);
        foreach (var l in s.Graph.Links)
        {
            if (!_edges.TryGetValue(l.Id, out var e)) continue;
            e.Gain = Db.ToGain(l.GainDb);
            // Flip/flop Switch: On sends to Out 1, Off sends to Out 2.
            bool idle = nodes.TryGetValue(l.From, out var from) && from.Type == NodeTypes.Switch
                && from.Fx.Switch.Mode == SwitchModes.FlipFlop && (l.FromPort == Ports.Out2) == from.Fx.Switch.On;
            e.Muted = l.Muted || idle;
        }
    }

    // Replay buffers outlive engine restarts, so a restart (or adding a pedal) doesn't lose the replay.
    private readonly Dictionary<string, ReplayBuffer> _replays = [];
    // Recordings that are open while the engine rebuilds (wires changed): handed to the new recorders.
    private readonly Dictionary<string, ClockedStream.OpenRecording> _carry = [];

    private ReplayBuffer ReplayFor(NodeConfig n)
    {
        if (!_replays.TryGetValue(n.Id, out var rb)) _replays[n.Id] = rb = new ReplayBuffer(n.Fx.Replay.Seconds);
        else rb.Resize(n.Fx.Replay.Seconds);
        return rb;
    }

    public bool HasReplay { get { lock (_lock) return _sinks.Any(s => s.Node.Type == NodeTypes.Replay && s.Stream != null); } }

    // ---- Grabbed takes: trim, play out, save ----

    private sealed class TakeState
    {
        public required ReplayTake Take;
        public long PlayStarted;   // Stopwatch timestamp; 0 = not playing
        public double PlayStart;   // where in the take playback began (seconds)
        public double PlayLength;  // seconds
    }
    private readonly Dictionary<string, TakeState> _takes = [];
    private int _takeVersion;

    /// <summary>Copies what the replay holds right now so it can be trimmed and played. Null if it has nothing yet.</summary>
    public ReplayTake? GrabReplay(string nodeId)
    {
        lock (_lock)
        {
            if (!_replays.TryGetValue(nodeId, out var rb)) return null;
            var data = rb.Grab();
            if (data.Length == 0) return null;
            StopTakeLocked(nodeId);
            var take = new ReplayTake(data) { Version = ++_takeVersion };
            _takes[nodeId] = new TakeState { Take = take };
            return take;
        }
    }

    public ReplayTake? TakeFor(string nodeId)
    {
        lock (_lock) return _takes.TryGetValue(nodeId, out var t) ? t.Take : null;
    }

    /// <summary>Plays the take out of the replay's socket (grabbing one first if there isn't one).</summary>
    public string PlayReplay(string nodeId, ReplayEdit? edit)
    {
        lock (_lock)
        {
            var src = _sources.FirstOrDefault(x => x.Node.Id == nodeId && x.Node.Type == NodeTypes.Replay);
            if (src?.Stream is not SoundboardStream sb) return "That Instant replay isn't running. Restart the engine.";
            if (!_takes.ContainsKey(nodeId) && GrabReplay(nodeId) == null) return "Nothing to play yet: the replay is still empty.";
            var st = _takes[nodeId];
            if (edit != null) st.Take.Edit = edit.Clamped(st.Take.Seconds);
            var e = st.Take.Edit.Clamped(st.Take.Seconds);
            sb.Play("take", st.Take.Render(e), 1f);
            st.PlayStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            st.PlayStart = e.Start;
            st.PlayLength = e.End - e.Start;
            return src.Outputs.Length == 0
                ? "▶ Playing, but nothing is wired to the replay's socket, so you won't hear it."
                : $"▶ Playing {st.PlayLength:0.0} s";
        }
    }

    public void StopReplay(string nodeId)
    {
        lock (_lock) StopTakeLocked(nodeId);
    }

    private void StopTakeLocked(string nodeId)
    {
        if (_sources.FirstOrDefault(x => x.Node.Id == nodeId && x.Node.Type == NodeTypes.Replay)?.Stream is SoundboardStream sb) sb.StopAll();
        if (_takes.TryGetValue(nodeId, out var st)) st.PlayStarted = 0;
    }

    /// <summary>Where playback is in the take (seconds), or null when it isn't playing.</summary>
    public double? ReplayPosition(string nodeId)
    {
        lock (_lock)
        {
            if (!_takes.TryGetValue(nodeId, out var st) || st.PlayStarted == 0) return null;
            double t = System.Diagnostics.Stopwatch.GetElapsedTime(st.PlayStarted).TotalSeconds;
            if (t >= st.PlayLength) { st.PlayStarted = 0; return null; }
            return st.PlayStart + t;
        }
    }

    /// <summary>Writes the trimmed take to the recordings folder. Returns the file path.</summary>
    public string SaveTake(string nodeId, string name, ReplayEdit? edit)
    {
        ReplayTake? take; string dir;
        lock (_lock)
        {
            take = _takes.TryGetValue(nodeId, out var st) ? st.Take : null;
            dir = _recordingsDir;
            if (take != null && edit != null) take.Edit = edit.Clamped(take.Seconds);
        }
        if (take == null) throw new InvalidOperationException("Grab the replay first.");
        var samples = take.Render();
        Directory.CreateDirectory(dir);
        var safe = string.Join("_", (string.IsNullOrWhiteSpace(name) ? "Replay" : name).Split(Path.GetInvalidFileNameChars()));
        var stamp = $"{safe} clip {DateTime.Now:yyyy-MM-dd HH-mm-ss}";
        var path = Path.Combine(dir, stamp + ".wav");
        for (int k = 2; File.Exists(path); k++) path = Path.Combine(dir, $"{stamp} ({k}).wav");
        File.WriteAllBytes(path, ReplayTake.ToWav(samples));
        Log.Info($"Saved replay clip: {path}");
        return path;
    }

    /// <summary>Saves the instant replay of one node (or all of them when nodeId is empty).</summary>
    public List<(string Name, string Path, double Seconds)> SaveReplays(string? nodeId)
    {
        List<(NodeConfig Node, ReplayBuffer Buf)> todo;
        string dir;
        lock (_lock)
        {
            todo = _sinks.Where(s => s.Node.Type == NodeTypes.Replay && (string.IsNullOrEmpty(nodeId) || s.Node.Id == nodeId)
                                     && _replays.ContainsKey(s.Node.Id))
                         .Select(s => (s.Node, _replays[s.Node.Id])).ToList();
            dir = _recordingsDir;
        }
        var saved = new List<(string, string, double)>();
        Directory.CreateDirectory(dir);
        foreach (var (node, buf) in todo)
        {
            var name = string.Join("_", (string.IsNullOrWhiteSpace(node.Name) ? "Replay" : node.Name).Split(Path.GetInvalidFileNameChars()));
            var stamp = $"{name} {DateTime.Now:yyyy-MM-dd HH-mm-ss}";
            var path = Path.Combine(dir, stamp + ".wav");
            for (int k = 2; File.Exists(path); k++) path = Path.Combine(dir, $"{stamp} ({k}).wav");
            double secs = buf.Save(path); // outside the engine lock: writing a few MB can take a moment
            if (secs > 0) { saved.Add((node.Name, path, secs)); Log.Info($"Saved replay: {path} ({secs:F0} s)"); }
        }
        return saved;
    }

    private void StartRecordingLocked()
    {
        foreach (var sink in _sinks)
        {
            if (sink.Node.Type != NodeTypes.Recorder || sink.Stream is not ClockedStream rec || rec.IsRecording) continue;
            if (_carry.Remove(sink.Node.Id, out var open))
            {
                rec.Attach(open);
                CurrentRecordings.Add(open.Path);
                continue;
            }
            try
            {
                Directory.CreateDirectory(_recordingsDir);
                var name = string.IsNullOrWhiteSpace(sink.Node.Name) ? "Recording" : sink.Node.Name;
                foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
                var stamp = $"{name} {DateTime.Now:yyyy-MM-dd HH-mm-ss}";
                var path = Path.Combine(_recordingsDir, stamp + ".wav");
                // Two recorders with the same name started together must not overwrite each other.
                for (int k = 2; File.Exists(path) || CurrentRecordings.Contains(path); k++)
                    path = Path.Combine(_recordingsDir, $"{stamp} ({k}).wav");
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
            if (sink.Stream is ClockedStream rec) rec.StopRecording();
        CloseCarried();
        CurrentRecordings.Clear();
    }

    private void StopLocked(bool handOver = false)
    {
        // Rebuilding while recording: keep each recorder's file open so the recording isn't cut into pieces.
        if (handOver && IsRecording)
            foreach (var sk in _sinks)
                if (sk.Node.Type == NodeTypes.Recorder && sk.Stream is ClockedStream cs && cs.Detach() is { } open)
                    _carry[sk.Node.Id] = open;
        foreach (var s in _sources) { try { s.Stream?.Dispose(); } catch { } s.Stream = null; }
        foreach (var f in _effects) { try { f.Pump?.Dispose(); } catch { } f.Pump = null; }
        foreach (var s in _sinks) { try { s.Stream?.Dispose(); } catch { } s.Stream = null; }
        _sources = [];
        _effects = [];
        _sinks = [];
        _edges = [];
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
