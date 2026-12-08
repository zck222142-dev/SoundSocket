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
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
            File.Move(tmp, _path, overwrite: true);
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

    public static AppSettings Clone(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, Json), Json)!;

    /// <summary>Fixes up anything missing or invalid so the engine can trust the data.</summary>
    public static AppSettings Normalize(AppSettings s)
    {
        s.Graph ??= new GraphConfig();
        s.Graph.Nodes ??= [];
        s.Graph.Links ??= [];
        s.Hotkeys ??= [];
        s.VirtualDevices ??= [];
        s.Scenes ??= [];
        foreach (var sc in s.Scenes) { sc.Nodes ??= []; sc.Links ??= []; sc.Name ??= "Scene"; }
        if (s.ActiveScene != null && s.Scenes.All(sc => sc.Id != s.ActiveScene)) s.ActiveScene = null;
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
            n.Fx.Switch.Mode ??= SwitchModes.Toggle;
            if (n.Type == NodeTypes.Soundboard) n.Clips ??= [];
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
            if (!NodeTypes.HasOutput(a.Type) || !NodeTypes.HasInput(b.Type)) continue;
            // Only a Ducker has a trigger socket.
            if (l.ToPort != Ports.Side || b.Type != NodeTypes.Ducker) l.ToPort = null;
            if (kept.Any(k => k.From == l.From && k.To == l.To && k.ToPort == l.ToPort)) continue;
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
        return s;
    }
}
