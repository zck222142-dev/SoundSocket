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
        foreach (var n in s.Graph.Nodes)
        {
            n.Fx ??= new FxConfig();
            n.Fx.Gate ??= new GateConfig();
            n.Fx.Eq ??= new EqConfig();
            n.Fx.Eq.Bands ??= [];
            n.Fx.Compressor ??= new CompressorConfig();
            n.Name ??= "";
        }
        // Drop links that point at missing nodes or go the wrong way.
        var nodes = s.Graph.Nodes.ToDictionary(n => n.Id);
        s.Graph.Links = s.Graph.Links
            .Where(l => nodes.TryGetValue(l.From, out var a) && nodes.TryGetValue(l.To, out var b)
                        && NodeTypes.IsSource(a.Type) && NodeTypes.IsSink(b.Type))
            .GroupBy(l => (l.From, l.To)).Select(g => g.First())
            .ToList();
        if (s.Port is < 1024 or > 65535) s.Port = 8417;
        return s;
    }
}
