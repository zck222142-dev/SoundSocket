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
                var first = new SceneFile { Name = "Scene 1", Graph = _settings.Graph, Presets = _settings.Scenes, ActivePreset = _settings.ActiveScene };
                SceneStore.Save(first);
                _workspaces = [first];
            }
            var chosen = _workspaces.FirstOrDefault(s => s.Id == _settings.CurrentScene) ?? _workspaces[0];
            UseWorkspace(chosen);
        }
    }

    /// <summary>Puts a scene's pedals, wires and presets into the live settings. Caller holds the lock.</summary>
    private void UseWorkspace(SceneFile scene)
    {
        _workspace = scene;
        _settings.CurrentScene = scene.Id;
        _settings.Graph = scene.Graph;
        _settings.Scenes = scene.Presets;
        _settings.ActiveScene = scene.ActivePreset;
        Revision++;
    }

    /// <summary>Writes the open scene's current pedals, wires and presets to its file. Caller holds the lock.</summary>
    private void SyncWorkspace()
    {
        if (_workspace == null) return;
        _workspace.Graph = _settings.Graph;
        _workspace.Presets = _settings.Scenes;
        _workspace.ActivePreset = _settings.ActiveScene;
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
        Log.Info($"Switched to scene \"{_workspace?.Name}\".");
        return $"Scene: {_workspace?.Name}";
    }

    /// <summary>Makes a new, empty scene and switches to it. Other scenes are not changed.</summary>
    public string CreateWorkspace(string? name)
    {
        var scene = new SceneFile
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"Scene {_workspaces.Count + 1}" : name.Trim(),
            Graph = new GraphConfig(),
        };
        try { SceneStore.Save(scene); }
        catch (Exception e) { return $"Couldn't make the scene: {e.Message}"; }
        lock (_lock) _workspaces.Add(scene);
        return SwitchWorkspace(scene.Id);
    }
}

public sealed record WorkspaceName(string? Name);

public sealed record WorkspaceId(string? Id);
