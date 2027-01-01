using System.Text.Json;
using SoundSocket.Platform;

namespace SoundSocket.Settings;

public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly object _lock = new();

    public SettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.ConfigDir, "settings.json");
    }

    public string FilePath => _path;

    public AppSettings Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_path))
                {
                    var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), Json);
                    if (s != null) return Normalize(s);
                }
            }
            catch (Exception e)
            {
                // Keep a copy of the broken file so nothing is lost, then start fresh.
                Log.Warn($"Settings file couldn't be read ({e.Message}). Starting with defaults.");
                try { File.Copy(_path, _path + ".broken", overwrite: true); } catch { }
            }
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            var json = JsonSerializer.Serialize(settings, Json);
            // Antivirus or a backup tool can hold the file for a moment: retry briefly.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, _path, overwrite: true);
                    return;
                }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 10)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    /// <summary>True if you can get from "start" to "goal" by following links.</summary>
    public static bool Reaches(IReadOnlyList<LinkConfig> links, string start, string goal)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (id == goal) return true;
            if (!seen.Add(id)) continue;
            foreach (var l in links) if (l.From == id) stack.Push(l.To);
        }
        return false;
    }

    /// <summary>
    /// Version 0.1 had effects built into each mic/output node. Turn any that were switched on
    /// into pedal nodes wired in the same place, so nothing is lost.
    /// </summary>
    internal static void MigrateOldEffects(GraphConfig g)
    {
        foreach (var node in g.Nodes.ToList())
        {
            if (NodeTypes.IsEffect(node.Type)) continue;
            var fx = node.Fx;
            var chain = new List<NodeConfig>();
            void Add(string type, string name)
            {
                var pedal = new NodeConfig
                {
                    Type = type,
                    Name = $"{node.Name} {name}".Trim(),
                    Fx = new FxConfig { Gate = fx.Gate, Eq = fx.Eq, Compressor = fx.Compressor },
                };
                chain.Add(pedal);
            }
            if (fx.Gate.Enabled) Add(NodeTypes.Gate, "Gate");
            if (fx.Eq.Enabled) Add(NodeTypes.Eq, "EQ");
            if (fx.Compressor.Enabled) Add(NodeTypes.Compressor, "Compressor");
            fx.Gate.Enabled = fx.Eq.Enabled = fx.Compressor.Enabled = false;
            if (chain.Count == 0) continue;

            bool isSource = NodeTypes.IsSource(node.Type);
            for (int i = 0; i < chain.Count; i++)
            {
                chain[i].X = isSource ? node.X + 290 * (i + 1) : node.X - 290 * (chain.Count - i);
                chain[i].Y = node.Y + 40;
                g.Nodes.Add(chain[i]);
            }
            for (int i = 0; i + 1 < chain.Count; i++)
                g.Links.Add(new LinkConfig { From = chain[i].Id, To = chain[i + 1].Id });

            if (isSource)
            {
                // mic → [pedals] → wherever the mic used to go
                foreach (var l in g.Links.Where(l => l.From == node.Id).ToList()) l.From = chain[^1].Id;
                g.Links.Add(new LinkConfig { From = node.Id, To = chain[0].Id });
            }
            else
            {
                // whatever went into the output → [pedals] → output
                foreach (var l in g.Links.Where(l => l.To == node.Id).ToList()) l.To = chain[0].Id;
                g.Links.Add(new LinkConfig { From = chain[^1].Id, To = node.Id });
            }
        }
    }

    /// <summary>Keeps expert settings in safe ranges.</summary>
    private static void NormalizeExpert(FxConfig f)
    {
        var eq = f.Eq;
        eq.Bands ??= [];
        if (eq.Bands.Count > EqConfig.MaxBands) eq.Bands = eq.Bands.Take(EqConfig.MaxBands).ToList();
        eq.OutputDb = Math.Clamp(eq.OutputDb, -24, 24);
        foreach (var b in eq.Bands)
        {
            if (!EqBandTypes.All.Contains(b.Type)) b.Type = EqBandTypes.Peak;
            if (!EqBand.Slopes.Contains(b.Slope)) b.Slope = 12;
            if (!EqChannels.All.Contains(b.Channel)) b.Channel = EqChannels.Stereo;
            b.Freq = Math.Clamp(b.Freq, 10, 22000);
            b.Q = Math.Clamp(b.Q, 0.1, 30);
            b.GainDb = Math.Clamp(b.GainDb, -30, 30);
            b.ThresholdDb = Math.Clamp(b.ThresholdDb, -80, 0);
            b.AttackMs = Math.Clamp(b.AttackMs, 0.5, 500);
            b.ReleaseMs = Math.Clamp(b.ReleaseMs, 5, 3000);
        }
        var c = f.Compressor;
        if (c.Detection is not (CompressorDetection.Peak or CompressorDetection.Rms)) c.Detection = CompressorDetection.Peak;
        c.KneeDb = Math.Clamp(c.KneeDb, 0, 24);
        c.SidechainLowCutHz = Math.Clamp(c.SidechainLowCutHz, 0, 1000);
        c.LookaheadMs = Math.Clamp(c.LookaheadMs, 0, 10);
        c.Mix = Math.Clamp(c.Mix, 0, 1);
        var g = f.Gate;
        g.HysteresisDb = Math.Clamp(g.HysteresisDb, 0, 20);
        g.SidechainLowCutHz = Math.Clamp(g.SidechainLowCutHz, 0, 2000);
        g.SidechainHighCutHz = g.SidechainHighCutHz <= 0 ? 0 : Math.Clamp(g.SidechainHighCutHz, 500, 20000);
        g.LookaheadMs = Math.Clamp(g.LookaheadMs, 0, 10);
    }

    public static AppSettings Clone(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, Json), Json)!;

    /// <summary>Fixes up anything missing or invalid so the engine can trust the data.</summary>
    public static AppSettings Normalize(AppSettings s)
    {
        s.Graph ??= new GraphConfig();
        s.Graph.Nodes ??= [];
        s.Graph.Links ??= [];
        s.Hotkeys ??= [];
        s.DefaultSkin = Skins.Clean(s.DefaultSkin);
        s.DefaultCustomColors = Skins.CleanColors(s.DefaultCustomColors);
        s.VirtualDevices ??= [];
        s.Midi ??= new MidiConfig();
        s.Midi.Mappings ??= [];
        s.Midi.Mappings.RemoveAll(m => m == null);
        foreach (var m in s.Midi.Mappings)
        {
            if (m.Kind is not (MidiKinds.Cc or MidiKinds.Note)) m.Kind = MidiKinds.Cc;
            m.Channel = Math.Clamp(m.Channel, -1, 15);
            m.Number = Math.Clamp(m.Number, -1, 127);
            if (string.IsNullOrEmpty(m.Id)) m.Id = Guid.NewGuid().ToString("n")[..8];
        }
        // Shared or hand-edited setups can have missing/duplicate ids or broken entries.
        s.Graph.Nodes.RemoveAll(n => n == null || string.IsNullOrWhiteSpace(n.Type));
        s.Graph.Links.RemoveAll(l => l == null || string.IsNullOrEmpty(l.From) || string.IsNullOrEmpty(l.To));
        s.Hotkeys.RemoveAll(h => h == null);
        foreach (var n in s.Graph.Nodes) if (string.IsNullOrWhiteSpace(n.Id)) n.Id = Guid.NewGuid().ToString("n")[..8];
        var linkIds = new HashSet<string>();
        foreach (var l in s.Graph.Links)
            if (string.IsNullOrWhiteSpace(l.Id) || !linkIds.Add(l.Id)) { l.Id = Guid.NewGuid().ToString("n")[..8]; linkIds.Add(l.Id); }
        foreach (var n in s.Graph.Nodes)
        {
            n.Fx ??= new FxConfig();
            n.Fx.Gate ??= new GateConfig();
            n.Fx.Eq ??= new EqConfig();
            n.Fx.Eq.Bands ??= [];
            n.Fx.Compressor ??= new CompressorConfig();
            n.Fx.Limiter ??= new LimiterConfig();
            n.Fx.Denoise ??= new DenoiseConfig();
            n.Fx.Ducker ??= new DuckerConfig();
            n.Fx.Stereo ??= new StereoConfig();
            n.Fx.Delay ??= new DelayConfig();
            n.Fx.Reverb ??= new ReverbConfig();
            n.Fx.DeEsser ??= new DeEsserConfig();
            n.Fx.Pitch ??= new PitchConfig();
            n.Fx.Leveler ??= new LevelerConfig();
            n.Fx.Modulation ??= new ModulationConfig();
            n.Fx.Distortion ??= new DistortionConfig();
            n.Fx.Gain ??= new GainConfig();
            n.Fx.Switch ??= new SwitchConfig();
            if (n.Fx.Switch.Mode is not (SwitchModes.Toggle or SwitchModes.HoldToTalk or SwitchModes.HoldToMute or SwitchModes.FlipFlop))
                n.Fx.Switch.Mode = SwitchModes.Toggle;
            if (n.Type == NodeTypes.Soundboard) n.Clips ??= [];
            NormalizeExpert(n.Fx);
            if (n.Type is NodeTypes.Switch or NodeTypes.Fader) n.Bypass = false; // see AudioEngine: these can't be bypassed
            n.Fx.Replay ??= new ReplayConfig();
            n.Fx.Echo ??= new EchoConfig();
            if (!EchoConfig.Choices.Contains(n.Fx.Echo.MaxDelayMs)) n.Fx.Echo.MaxDelayMs = 250;
            n.Fx.Echo.Suppression = Math.Clamp(n.Fx.Echo.Suppression, 0, 1);
            if (!ReplayConfig.Choices.Contains(n.Fx.Replay.Seconds)) n.Fx.Replay.Seconds = 60;
            n.Fx.Fader ??= new FaderConfig();
            n.Fx.Fader.Level = Math.Clamp(n.Fx.Fader.Level, 0, 1);
            n.Fx.Fader.LastLevel = Math.Clamp(n.Fx.Fader.LastLevel, 0, 1);
            n.Name ??= "";
        }
        MigrateOldEffects(s.Graph);

        // Drop links that point at missing nodes, go the wrong way, repeat, or make a loop.
        var nodes = s.Graph.Nodes.GroupBy(n => n.Id).Select(g => g.First()).ToList();
        s.Graph.Nodes = nodes;
        var byId = nodes.ToDictionary(n => n.Id);
        var kept = new List<LinkConfig>();
        foreach (var l in s.Graph.Links)
        {
            if (l.From == l.To) continue;
            if (!byId.TryGetValue(l.From, out var a) || !byId.TryGetValue(l.To, out var b)) continue;
            if (NodeTypes.IsRack(a.Type) || NodeTypes.IsRack(b.Type))
            {
                // Rack blocks: a wire joins a block's output to an input socket of another Rack block, or to a control
                // socket on a pedal (Mute, Bypass, Level). Both ends must agree on the kind (exec, bool or number).
                // Audio never uses these.
                if (!NodeTypes.IsRack(a.Type)) continue;
                if (NodeTypes.RackOutput(a.Type) is not { } kind || l.FromPort != kind) continue;
                var sockets = NodeTypes.IsRack(b.Type) ? NodeTypes.RackInputs(b.Type) : NodeTypes.PedalInputs(b.Type);
                if (l.ToPort == null || !sockets.TryGetValue(l.ToPort, out var want) || want != kind) continue;
                if (kept.Any(k => k.From == l.From && k.To == l.To && k.FromPort == l.FromPort && k.ToPort == l.ToPort)) continue;
                if (Reaches(kept, l.To, l.From)) continue; // would create a loop
                kept.Add(l);
                continue;
            }
            if (!NodeTypes.HasOutput(a.Type) || !NodeTypes.HasInput(b.Type)) continue;
            // Only a Ducker has a trigger socket.
            if (l.ToPort != Ports.Side || !NodeTypes.HasSideInput(b.Type)) l.ToPort = null;
            // Only a Switch in flip/flop mode has a second output; otherwise the wire joins the normal one.
            if (l.FromPort != Ports.Out2 || a.Type != NodeTypes.Switch || a.Fx.Switch.Mode != SwitchModes.FlipFlop) l.FromPort = null;
            if (kept.Any(k => k.From == l.From && k.To == l.To && k.ToPort == l.ToPort && k.FromPort == l.FromPort)) continue;
            if (Reaches(kept, l.To, l.From)) continue; // would create a loop
            kept.Add(l);
        }
        s.Graph.Links = kept;
        if (s.Port is < 1024 or > 65535) s.Port = 8417;
        if (s.GridSize is < 5 or > 200) s.GridSize = 22;
        foreach (var n in s.Graph.Nodes)
        {
            if (n.Color is { Length: > 32 }) n.Color = null; // colors are short strings like "#e53e3e"
            if (n.Text is { Length: > 5000 }) n.Text = n.Text[..5000];
        }
        foreach (var l in s.Graph.Links)
            if (l.Color is { Length: > 32 }) l.Color = null;
        foreach (var n in s.Graph.Nodes)
        {
            var d = n.Fx?.Denoise;
            if (d == null) continue;
            if (d.Engine == NoiseEngines.SocketAi) d.Engine = NoiseEngines.Ssns1;
            if (d.Engine is not (NoiseEngines.Basic or NoiseEngines.Nsnet2 or NoiseEngines.Ssns1 or NoiseEngines.Ssns2)) d.Engine = NoiseEngines.Basic;
            d.AiReductionDb = double.IsFinite(d.AiReductionDb) ? Math.Clamp(d.AiReductionDb, -80, -3) : -60;
        }
        // A hotkey whose node, wire, scene or sound was deleted would still be registered with Windows,
        // which "eats" that key in every app while doing nothing. Drop it with the thing it was for.
        s.Hotkeys.RemoveAll(h => TargetGone(h.Action, h.Target, s));
        // Bend points: drop broken ones, keep each wire's list pointing at points that exist,
        // and forget points no wire uses any more.
        s.Graph.Points ??= [];
        var pointIds = new HashSet<string>();
        s.Graph.Points.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Id) || !pointIds.Add(p.Id)
                                      || !double.IsFinite(p.X) || !double.IsFinite(p.Y));
        foreach (var l in s.Graph.Links)
        {
            if (l.Via == null) continue;
            l.Via.RemoveAll(id => id == null || !pointIds.Contains(id));
            for (int i = l.Via.Count - 1; i > 0; i--) if (l.Via[i] == l.Via[i - 1]) l.Via.RemoveAt(i);
            if (l.Via.Count == 0) l.Via = null;
        }
        var usedPoints = s.Graph.Links.Where(l => l.Via != null).SelectMany(l => l.Via!).ToHashSet();
        s.Graph.Points.RemoveAll(p => !usedPoints.Contains(p.Id));
        return s;
    }

    /// <summary>A board with nothing built on it yet: no wires, and only the mic and headphones.</summary>
    public static bool LooksFresh(GraphConfig g) =>
        g.Links.Count == 0 && g.Nodes.Count <= 2 && g.Nodes.All(n => n.Id is "mic" or "speakers");

    /// <summary>True when an action names a target (node, wire, scene, sound) that no longer exists.</summary>
    public static bool TargetGone(string? action, string? target, AppSettings s)
    {
        if (string.IsNullOrEmpty(target)) return false; // not picked yet, or an action that needs none
        bool Node(string id) => s.Graph.Nodes.Any(n => n.Id == id);
        return action switch
        {
            HotkeyActions.ToggleLink => !s.Graph.Links.Any(l => l.Id == target),
            HotkeyActions.Clip => target.Split('/') is not [var board, var clip]
                || !s.Graph.Nodes.Any(n => n.Id == board && (n.Clips?.Any(c => c.Id == clip) ?? false)),
            HotkeyActions.Restart or HotkeyActions.Record or HotkeyActions.MuteAll => false,
            _ => !Node(target),
        };
    }
}
