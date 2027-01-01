using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Api;

/// <summary>Rack: the blocks on the canvas run as chains. A key press or timer block starts a chain; see RackGraph.</summary>
public sealed partial class AppState
{
    private System.Threading.Timer? _rackTimer;
    private readonly Dictionary<string, DateTime> _rackNext = new();
    private readonly Dictionary<string, double> _rackCounters = new();

    private void StartRack()
    {
        _rackTimer ??= new System.Threading.Timer(_ => RackTick(), null, 250, 250);
    }

    /// <summary>Keybinds the app registers: the normal ones plus the key blocks on the canvas.</summary>
    private List<HotkeyBinding> EffectiveHotkeys(IEnumerable<HotkeyBinding> hotkeys)
    {
        var list = hotkeys.ToList();
        lock (_lock)
            foreach (var n in RackGraph.KeyTriggers(_settings.Graph))
                list.Add(new HotkeyBinding { Keys = n.RackKeys!.Trim(), Action = HotkeyActions.RunRack, Target = n.Id });
        return list;
    }

    /// <summary>Called on a timer: starts every timer block that is due.</summary>
    private void RackTick()
    {
        var due = new List<string>();
        lock (_lock)
        {
            if (_workspace == null) return;
            var now = DateTime.UtcNow;
            var live = new HashSet<string>();
            foreach (var n in RackGraph.TimerTriggers(_settings.Graph))
            {
                live.Add(n.Id);
                double secs = RackGraph.Seconds(n);
                if (!_rackNext.TryGetValue(n.Id, out var next))
                {
                    _rackNext[n.Id] = now.AddSeconds(secs); // first run one interval after the block appears
                    continue;
                }
                if (now < next) continue;
                _rackNext[n.Id] = now.AddSeconds(secs);
                due.Add(n.Id);
            }
            foreach (var id in _rackNext.Keys.Where(k => !live.Contains(k)).ToList()) _rackNext.Remove(id);
        }
        foreach (var id in due) Notify(RunRackTrigger(id));
    }

    /// <summary>The blocks changed (a block or wire was added, removed or edited): timers restart with them.</summary>
    private void RackChanged() => _rackNext.Clear();

    /// <summary>Runs the chain wired from a key or timer block, in order. Returns what happened, for the toast.</summary>
    public string RunRackTrigger(string? triggerId)
    {
        List<RackStep> steps;
        lock (_lock) steps = RackGraph.Run(_settings.Graph, triggerId ?? "", _rackCounters);
        if (steps.Count == 0) return "Nothing is wired from that block yet.";
        var msgs = new List<string>();
        foreach (var step in steps)
            msgs.Add(step.Action != null ? RunAction(step.Action, step.Target) : SetSliderLevel(step.Target, step.Level));
        return string.Join(" ", msgs);
    }

    /// <summary>A Rack Set slider block: puts a Slider pedal at a level from 0 to 1.</summary>
    private string SetSliderLevel(string? target, double level)
    {
        var s = Settings;
        var node = s.Graph.Nodes.FirstOrDefault(n => n.Id == target);
        if (node == null) return "Set slider: pick a Slider pedal.";
        if (node.Type != NodeTypes.Fader) return $"Set slider: {node.Name} isn't a Slider pedal.";
        double lvl = Math.Round(Math.Clamp(double.IsNaN(level) ? 0 : level, 0, 1), 3);
        var id = node.Id;
        ApplyAction(s, x =>
        {
            if (NodeIn(x, id) is { Type: NodeTypes.Fader } f)
            {
                f.Fx.Fader.Level = lvl;
                if (lvl > 0.001) f.Fx.Fader.LastLevel = lvl;
            }
        });
        return $"{node.Name}: {Math.Round(lvl * 100)}%";
    }
}
