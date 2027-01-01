using System.Text.Json;
using SoundSocket.Platform;

namespace SoundSocket.Settings;

/// <summary>
/// One complete setup: its own pedals, devices, wires and presets. Only the selected scene runs;
/// the others aren't loaded, so they process no audio. Each scene is saved as its own file in
/// the scenes folder, next to settings.json (which keeps the settings that are the same for every scene).
/// </summary>
public sealed class SceneFile
{
    public int Version { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "Scene 1";
    public GraphConfig Graph { get; set; } = GraphConfig.CreateDefault();
    /// <summary>Keybinds for this scene's pedals. Each scene has its own, so the same key can be used in two scenes.</summary>
    /// <summary>null means the file was saved before scenes had keybinds; the app fills it in from the old settings.</summary>
    public List<HotkeyBinding>? Hotkeys { get; set; }
    /// <summary>The look for this scene (see Skins). Set with "Set as global" to copy it to every scene.</summary>
    public string Skin { get; set; } = Skins.Classic;
    /// <summary>"normal" or "rack" (see SceneModes). Rack blocks only run in a rack scene.</summary>
    public string Mode { get; set; } = SceneModes.Normal;
    /// <summary>The colors of a custom look (only the slots the person changed).</summary>
    public Dictionary<string, string> CustomColors { get; set; } = new();
}

/// <summary>How a scene is used: Normal (pedals only) or Rack (beta: Rack blocks run too).</summary>
public static class SceneModes
{
    public const string Normal = "normal";
    public const string Rack = "rack";
    public static string Clean(string? m) => m == Rack ? Rack : Normal;
}

public static class SceneStore
{
    /// <summary>Where scene files live: %AppData%\SoundSocket\scenes (Linux: ~/.config/soundsocket/scenes).</summary>
    public static string Dir => Path.Combine(AppPaths.ConfigDir, "scenes");

    public static string FileFor(string id) => Path.Combine(Dir, id + ".json");

    /// <summary>Every scene file, in name order. A file that can't be read is skipped and logged, not deleted.</summary>
    public static List<SceneFile> LoadAll()
    {
        var result = new List<SceneFile>();
        if (!Directory.Exists(Dir)) return result;
        foreach (var path in Directory.EnumerateFiles(Dir, "*.json"))
        {
            try
            {
                var s = JsonSerializer.Deserialize<SceneFile>(File.ReadAllText(path), SettingsStore.Json);
                if (s == null) continue;
                s.Graph ??= GraphConfig.CreateDefault();
                s.Skin = Skins.Clean(s.Skin);
                s.CustomColors = Skins.CleanColors(s.CustomColors);
                s.Mode = SceneModes.Clean(s.Mode);
                result.Add(s);
            }
            catch (Exception e)
            {
                Log.Warn($"Scene file {Path.GetFileName(path)} couldn't be read ({e.Message}). It was left as it is.");
            }
        }
        return result.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Writes a scene file. Same safe write as settings: a temporary file, then a move.</summary>
    public static void Save(SceneFile scene)
    {
        Directory.CreateDirectory(Dir);
        var path = FileFor(scene.Id);
        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(scene, SettingsStore.Json);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 10)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// First run with scenes: moves the current setup (pedals, wires, presets) into a scene called "Scene 1".
    /// Runs once: if the scenes folder already has a file, nothing happens. settings.json is left as it is,
    /// so the setup is never lost even if the migration goes wrong.
    /// </summary>
    public static SceneFile? MigrateIfNeeded(AppSettings settings)
    {
        if (Directory.Exists(Dir) && Directory.EnumerateFiles(Dir, "*.json").Any()) return null;

        var scene = new SceneFile
        {
            Name = "Scene 1",
            Graph = settings.Graph,
            Hotkeys = settings.Hotkeys,
            Skin = Skins.Clean(settings.DefaultSkin),
            CustomColors = Skins.CleanColors(settings.DefaultCustomColors),
        };
        Save(scene);
        Log.Info($"Moved the current setup into \"{scene.Name}\" ({Path.GetFileName(FileFor(scene.Id))}).");
        return scene;
    }
}
