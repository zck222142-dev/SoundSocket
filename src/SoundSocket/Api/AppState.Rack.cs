using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Api;

/// <summary>Rack: rules made from Rack blocks on the canvas. A trigger block wired to an action block is one rule.</summary>
public sealed partial class AppState
{
    private System.Threading.Timer? _rackTimer;
    private readonly Dictionary<string, DateTime> _rackNext = new();

    private void StartRack()
    {
        _rackTimer ??= new System.Threading.Timer(_ => RackTick(), null, 250, 250);
    }

    /// <summary>Keybinds the app registers: the normal ones plus the hotkey rules on the canvas.</summary>
    private List<HotkeyBinding> EffectiveHotkeys(IEnumerable<HotkeyBinding> hotkeys)
    {
        var list = hotkeys.ToList();
        lock (_lock)
            if (_workspace?.Mode == SceneModes.Rack)
            foreach (var r in RackRules.FromGraph(_settings.Graph))
                if (r.Trigger == RackTriggers.Hotkey && r.Keys != null)
                    list.Add(new HotkeyBinding { Keys = r.Keys, Action = r.Action, Target = r.Target });
        return list;
    }

    /// <summary>Called on a timer: runs every timer rule that is due.</summary>
    private void RackTick()
    {
        var due = new List<RackRule>();
        lock (_lock)
        {
            if (_workspace == null || _workspace.Mode != SceneModes.Rack) return;
            var now = DateTime.UtcNow;
            var live = new HashSet<string>();
            foreach (var r in RackRules.FromGraph(_settings.Graph))
            {
                if (r.Trigger != RackTriggers.Timer) continue;
                live.Add(r.Id);
                if (!_rackNext.TryGetValue(r.Id, out var next))
                {
                    _rackNext[r.Id] = now.AddSeconds(r.Seconds); // first run one interval after the rule appears
                    continue;
                }
                if (now < next) continue;
                _rackNext[r.Id] = now.AddSeconds(r.Seconds);
                due.Add(r);
            }
            foreach (var id in _rackNext.Keys.Where(k => !live.Contains(k)).ToList()) _rackNext.Remove(id);
        }
        foreach (var r in due) FireRule(r);
    }

    /// <summary>The rules changed (a wire or block was added, removed or edited): timers restart with the new rules.</summary>
    private void RackChanged() => _rackNext.Clear();

    private void FireRule(RackRule r)
    {
        try { Notify(RunAction(r.Action, r.Target)); }
        catch (Exception e) { Log.Warn($"Rack rule \"{r.Name}\" failed: {e.Message}"); }
    }
}
