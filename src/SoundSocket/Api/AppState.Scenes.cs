using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Api;

/// <summary>
/// Scenes: each one is its own complete setup (pedals, wires, devices, presets) in its own file.
/// Only the open scene runs. Switching saves the open one, then loads the other, so the engine
/// starts it fresh and the others aren't loaded at all.
/// </summary>
public sealed partial class AppState
{
    private SceneFile? _workspace;
    private List<SceneFile> _workspaces = [];

    /// <summary>Every scene (name, id), for the scene bar.</summary>
    public IReadOnlyList<SceneFile> Workspaces { get { lock (_lock) return _workspaces.ToList(); } }

    /// <summary>The open scene's id, or null if there isn't one yet.</summary>
    public string? CurrentWorkspaceId { get { lock (_lock) return _workspace?.Id; } }

    /// <summary>Opens the scene the settings remember (or the first one). Call before the engine starts.</summary>
    private void LoadWorkspace()
    {
        lock (_lock)
        {
            _workspaces = SceneStore.LoadAll();
            if (_workspaces.Count == 0)
            {
                // Only if the first-run copy failed. Keep the setup the app already has.
                var first = new SceneFile { Name = "Scene 1", Graph = _settings.Graph, Hotkeys = _settings.Hotkeys };
                SceneStore.Save(first);
                _workspaces = [first];
            }
            var chosen = _workspaces.FirstOrDefault(s => s.Id == _settings.CurrentScene) ?? _workspaces[0];
            // Scene files saved before scenes had keybinds carry none. The scene that was open gets the
            // keybinds from settings.json, the others start with none. Nothing is ever replaced with an empty list.
            foreach (var sc in _workspaces)
                sc.Hotkeys ??= sc.Id == chosen.Id ? _settings.Hotkeys.ToList() : [];
            UseWorkspace(chosen);
        }
    }

    /// <summary>Puts a scene's pedals, wires and presets into the live settings. Caller holds the lock.</summary>
    private void UseWorkspace(SceneFile scene)
    {
        _workspace = scene;
        _rackNext.Clear(); // timers start again in the new scene
        _settings.CurrentScene = scene.Id;
        _settings.Graph = scene.Graph;
        // Keybinds that point at pedals in another scene are dropped here, not in the other scene.
        scene.Hotkeys ??= [];
        scene.Hotkeys.RemoveAll(h => h == null || SettingsStore.TargetGone(h.Action, h.Target, _settings));
        _settings.Hotkeys = scene.Hotkeys;
        Revision++;
    }

    /// <summary>Writes the open scene's current pedals, wires and presets to its file. Caller holds the lock.</summary>
    private void SyncWorkspace()
    {
        if (_workspace == null) return;
        _workspace.Graph = _settings.Graph;
        _workspace.Hotkeys = _settings.Hotkeys;
        try { SceneStore.Save(_workspace); }
        catch (Exception e) { Log.Error($"Couldn't save scene \"{_workspace.Name}\": {e.Message}"); }
    }

    /// <summary>Makes another scene the running one. Returns a message for the scene bar.</summary>
    public string SwitchWorkspace(string id)
    {
        lock (_lock)
        {
            var target = _workspaces.FirstOrDefault(s => s.Id == id);
            if (target == null) return "That scene doesn't exist anymore.";
            if (_workspace?.Id == id) return $"Already in {target.Name}.";
            SyncWorkspace();
            UseWorkspace(target);
        }
        SaveNow();
        RestartEngine();
        lock (_lock) HotkeyProblems = Hotkeys.Apply(EffectiveHotkeys(_settings.Hotkeys)).ToList();
        Log.Info($"Switched to scene \"{_workspace?.Name}\".");
        return $"Scene: {_workspace?.Name}";
    }

    /// <summary>Makes a new, empty scene and switches to it. Other scenes are not changed.</summary>
    /// <summary>The mode of the running scene.</summary>
    public string CurrentMode { get { lock (_lock) return _workspace?.Mode ?? SceneModes.Normal; } }

    /// <summary>Sets a scene's mode. The running scene's Rack rules start or stop at once.</summary>
    public string SetSceneMode(string id, string? mode)
    {
        lock (_lock)
        {
            var scene = _workspaces.FirstOrDefault(s => s.Id == id);
            if (scene == null) return "That scene is gone.";
            scene.Mode = SceneModes.Clean(mode);
            if (scene.Id == _workspace?.Id) SyncWorkspace();
            try { SceneStore.Save(scene); }
            catch (Exception e) { return $"Couldn't save the scene: {e.Message}"; }
            _rackNext.Clear();
            HotkeyProblems = Hotkeys.Apply(EffectiveHotkeys(_settings.Hotkeys)).ToList();
            return scene.Mode == SceneModes.Rack ? $"\"{scene.Name}\" is a Rack scene (beta)." : $"\"{scene.Name}\" is a normal scene.";
        }
    }

    public string CreateWorkspace(string? name, string? mode = null)
    {
        var scene = new SceneFile
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"Scene {_workspaces.Count + 1}" : name.Trim(),
            Mode = SceneModes.Clean(mode),
            Graph = new GraphConfig(),
            Skin = Skins.Clean(_settings.DefaultSkin),
            CustomColors = Skins.CleanColors(_settings.DefaultCustomColors),
            Hotkeys = [],
        };
        try { SceneStore.Save(scene); }
        catch (Exception e) { return $"Couldn't make the scene: {e.Message}"; }
        lock (_lock) _workspaces.Add(scene);
        return SwitchWorkspace(scene.Id);
    }

    /// <summary>The look of the running scene.</summary>
    public string CurrentSkin { get { lock (_lock) return _workspace?.Skin ?? Skins.Classic; } }

    /// <summary>The custom colors of the running scene.</summary>
    public Dictionary<string, string> CurrentColors { get { lock (_lock) return _workspace?.CustomColors.ToDictionary(k => k.Key, k => k.Value) ?? new(); } }

    /// <summary>
    /// Sets a scene's look. With global, every scene gets it and new scenes start with it too.
    /// </summary>
    public string SetSkin(string id, string? skin, bool global, Dictionary<string, string>? colors)
    {
        var look = Skins.Clean(skin);
        var picked = Skins.CleanColors(colors);
        lock (_lock)
        {
            var targets = global ? _workspaces.ToList() : _workspaces.Where(s => s.Id == id).ToList();
            if (targets.Count == 0) return "That scene doesn't exist anymore.";
            if (global)
            {
                _settings.DefaultSkin = look;
                _settings.DefaultCustomColors = picked;
            }
            foreach (var sc in targets)
            {
                sc.Skin = look;
                if (look == Skins.Custom && (colors != null || global)) sc.CustomColors = picked;
                try { SceneStore.Save(sc); }
                catch (Exception e) { return $"Couldn't save the look: {e.Message}"; }
            }
            Revision++;
            return global ? $"Every scene now uses {look}." : $"Look set to {look}.";
        }
    }

    /// <summary>Renames a scene. The running scene is saved first, so nothing is lost.</summary>
    public string RenameWorkspace(string id, string? name)
    {
        lock (_lock)
        {
            var scene = _workspaces.FirstOrDefault(s => s.Id == id);
            if (scene == null) return "That scene doesn't exist anymore.";
            SyncWorkspace();
            scene.Name = string.IsNullOrWhiteSpace(name) ? scene.Name : name.Trim();
            try { SceneStore.Save(scene); }
            catch (Exception e) { return $"Couldn't rename: {e.Message}"; }
            Revision++;
            return $"Renamed to {scene.Name}.";
        }
    }

    /// <summary>Deletes a scene's file. If it's the running one, another scene starts first. The last scene can't be deleted.</summary>
    public string DeleteWorkspace(string id)
    {
        string? switchTo = null;
        lock (_lock)
        {
            if (_workspaces.All(s => s.Id != id)) return "That scene doesn't exist anymore.";
            if (_workspaces.Count <= 1) return "Keep at least one scene. Make another one first.";
            if (_workspace?.Id == id) switchTo = _workspaces.First(s => s.Id != id).Id;
        }
        if (switchTo != null) SwitchWorkspace(switchTo);

        lock (_lock)
        {
            var scene = _workspaces.FirstOrDefault(s => s.Id == id);
            if (scene == null) return "That scene doesn't exist anymore.";
            try { File.Delete(SceneStore.FileFor(id)); }
            catch (Exception e) { return $"Couldn't delete: {e.Message}"; }
            _workspaces.Remove(scene);
            Log.Info($"Deleted scene \"{scene.Name}\".");
            Revision++;
            return $"Deleted {scene.Name}.";
        }
    }
}

public sealed record WorkspaceName(string? Name, string? Mode);

public sealed record WorkspaceMode(string? Id, string? Mode);

public sealed record WorkspaceId(string? Id);

public sealed record WorkspaceRename(string? Id, string? Name);

public sealed record WorkspaceSkin(string? Id, string? Skin, bool Global, Dictionary<string, string>? Colors);
