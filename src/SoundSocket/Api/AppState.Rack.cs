using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Api;

/// <summary>Rack: rules that run an action when their trigger fires (see RackRule).</summary>
public sealed partial class AppState
{
    private System.Threading.Timer? _rackTimer;
    private readonly Dictionary<string, DateTime> _rackNext = new();

    /// <summary>The open scene's Rack rules (a copy).</summary>
    public List<RackRule> CurrentRack { get { lock (_lock) return (_workspace?.Rack ?? []).ToList(); } }

    private void StartRack()
    {
        _rackTimer ??= new System.Threading.Timer(_ => RackTick(), null, 250, 250);
    }

    /// <summary>Keybinds the app registers: the normal ones plus the open scene's hotkey rules.</summary>
    private List<HotkeyBinding> EffectiveHotkeys(IEnumerable<HotkeyBinding> hotkeys)
    {
        var list = hotkeys.ToList();
        if (_workspace != null)
            foreach (var r in _workspace.Rack)
                if (r.Enabled && r.Trigger == RackTriggers.Hotkey && !string.IsNullOrWhiteSpace(r.Keys))
                    list.Add(new HotkeyBinding { Keys = r.Keys!, Action = r.Action, Target = r.Target });
        return list;
    }

    /// <summary>Replaces the open scene's Rack rules, saves the scene, and re-registers its keys.</summary>
    public string SetRack(List<RackRule> rules)
    {
        lock (_lock)
        {
            if (_workspace == null) return "Open a scene first.";
            SyncWorkspace();
            _workspace.Rack = RackRules.Clean(rules);
            SceneStore.Save(_workspace);
            _rackNext.Clear();
            HotkeyProblems = Hotkeys.Apply(EffectiveHotkeys(_settings.Hotkeys)).ToList();
        }
        return "Rack saved.";
    }

    /// <summary>Called on a timer: runs every timer rule that is due.</summary>
    private void RackTick()
    {
        var due = new List<RackRule>();
        lock (_lock)
        {
            if (_workspace == null) return;
            var now = DateTime.UtcNow;
            foreach (var r in _workspace.Rack)
            {
                if (!r.Enabled || r.Trigger != RackTriggers.Timer) continue;
                if (!_rackNext.TryGetValue(r.Id, out var next))
                {
                    _rackNext[r.Id] = now.AddSeconds(r.Seconds); // first run one interval after the scene opens
                    continue;
                }
                if (now < next) continue;
                _rackNext[r.Id] = now.AddSeconds(r.Seconds);
                due.Add(r);
            }
        }
        foreach (var r in due) FireRule(r);
    }

    private void FireRule(RackRule r)
    {
        try { Notify(RunAction(r.Action, r.Target)); }
        catch (Exception e) { Log.Warn($"Rack rule \"{r.Name}\" failed: {e.Message}"); }
    }
}

public sealed record RackSave(List<RackRule>? Rules);
