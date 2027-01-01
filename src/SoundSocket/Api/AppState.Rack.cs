using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Api;

/// <summary>Rack: the blocks on the canvas run as chains. A key press or timer block starts a chain; see RackGraph.</summary>
public sealed partial class AppState
{
    private System.Threading.Timer? _rackTimer;
    private readonly Dictionary<string, DateTime> _rackNext = new();
    private readonly Dictionary<string, double> _rackCounters = new();
    private readonly List<(DateTime Due, RackWait Wait)> _rackWaits = new(); // Delay and Repeat parts still to run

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
        RunDueWaits();
        foreach (var id in due) Notify(RunRackTrigger(id));
        ApplyRackPedals();
    }

    /// <summary>Runs the Delay and Repeat parts whose time has come. Their own later parts are queued again.</summary>
    private void RunDueWaits()
    {
        List<RackWait> due;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            due = _rackWaits.Where(x => x.Due <= now).Select(x => x.Wait).ToList();
            _rackWaits.RemoveAll(x => x.Due <= now);
        }
        foreach (var w in due)
        {
            RackRun run;
            lock (_lock)
            {
                if (_workspace == null) return;
                run = RackGraph.RunWait(_settings.Graph, w, _rackCounters);
                ScheduleWaits(run.Waits);
            }
            var msgs = RunSteps(run.Steps);
            if (msgs.Count > 0) Notify(string.Join(" ", msgs));
            ApplyRackPedals();
        }
    }

    /// <summary>Sets Mute, Bypass and Level on pedals that a Rack wire drives. Only changes what differs, so an idle rack saves nothing.</summary>
    private void ApplyRackPedals()
    {
        List<PedalSet> sets;
        lock (_lock)
        {
            if (_workspace == null) return;
            sets = RackGraph.PedalValues(_settings.Graph, _rackCounters);
            sets = sets.Where(p => PedalDiffers(p)).ToList();
        }
        if (sets.Count == 0) return;
        ApplyAction(null!, x =>
        {
            foreach (var p in sets)
            {
                if (NodeIn(x, p.NodeId) is not { } n) continue;
                switch (p.Prop)
                {
                    case "mute": n.Muted = p.Value > 0.5; break;
                    case "bypass": n.Bypass = p.Value > 0.5; break;
                    case "level":
                        double lvl = Math.Round(Math.Clamp(p.Value, 0, 1), 3);
                        n.Fx.Fader.Level = lvl;
                        if (lvl > 0.001) n.Fx.Fader.LastLevel = lvl;
                        break;
                }
            }
        });
    }

    /// <summary>Whether a pedal's current value is different from what the Rack wire sets. Called under the lock.</summary>
    private bool PedalDiffers(PedalSet p)
    {
        var n = _settings.Graph.Nodes.FirstOrDefault(x => x.Id == p.NodeId);
        if (n == null) return false;
        return p.Prop switch
        {
            "mute" => n.Muted != (p.Value > 0.5),
            "bypass" => n.Bypass != (p.Value > 0.5),
            "level" => Math.Abs(n.Fx.Fader.Level - Math.Clamp(p.Value, 0, 1)) > 0.0005,
            _ => false,
        };
    }

    /// <summary>The blocks changed (a block or wire was added, removed or edited): timers restart with them.</summary>
    private void RackChanged() => _rackNext.Clear();

    /// <summary>Runs the chain wired from a key or timer block, in order. Returns what happened, for the toast.</summary>
    public string RunRackTrigger(string? triggerId)
    {
        RackRun run;
        lock (_lock)
        {
            run = RackGraph.RunWithWaits(_settings.Graph, triggerId ?? "", _rackCounters);
            ScheduleWaits(run.Waits);
        }
        var msgs = RunSteps(run.Steps);
        ApplyRackPedals();
        if (msgs.Count == 0 && run.Waits.Count == 0) return "Nothing is wired from that block yet.";
        return string.Join(" ", msgs);
    }

    /// <summary>Queues the parts of a chain that run later. Called under the lock.</summary>
    private void ScheduleWaits(IEnumerable<RackWait> waits)
    {
        var now = DateTime.UtcNow;
        foreach (var w in waits) _rackWaits.Add((now.AddSeconds(w.Interval), w));
    }

    /// <summary>Does each step: an action on its target, or a slider set to a number. Returns what happened.</summary>
    private List<string> RunSteps(List<RackStep> steps)
    {
        var msgs = new List<string>();
        foreach (var step in steps)
            msgs.Add(step.Action != null ? RunAction(step.Action, step.Target) : SetSliderLevel(step.Target, step.Level));
        return msgs;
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
