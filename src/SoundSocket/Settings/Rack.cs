namespace SoundSocket.Settings;

/// <summary>What starts a Rack rule.</summary>
public static class RackTriggers
{
    /// <summary>A keybind press.</summary>
    public const string Hotkey = "hotkey";
    /// <summary>Every few seconds (Seconds), while the scene runs.</summary>
    public const string Timer = "timer";

    public static readonly string[] All = [Hotkey, Timer];
}

/// <summary>
/// One Rack rule, built from a wire between a trigger block and an action block on the canvas.
/// Rules are not stored on their own: the blocks and wires are the source of truth (see FromGraph).
/// </summary>
public sealed class RackRule
{
    /// <summary>The id of the wire that makes this rule.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Trigger { get; set; } = RackTriggers.Hotkey;
    /// <summary>For the hotkey trigger, like "Ctrl+Alt+M".</summary>
    public string? Keys { get; set; }
    /// <summary>For the timer trigger: how often it fires, in seconds.</summary>
    public double Seconds { get; set; } = 10;
    /// <summary>A HotkeyActions value, e.g. ToggleMute or ToggleSwitch.</summary>
    public string Action { get; set; } = HotkeyActions.ToggleMute;
    /// <summary>Node or link id, for actions that need one.</summary>
    public string? Target { get; set; }
}

public static class RackRules
{
    /// <summary>
    /// The rules on the canvas: every wire from a trigger block's Rack socket to an action block's Rack socket.
    /// A trigger with no keys, or an unknown trigger kind, makes no rule.
    /// </summary>
    public static List<RackRule> FromGraph(GraphConfig g)
    {
        var byId = g.Nodes.ToDictionary(n => n.Id);
        var rules = new List<RackRule>();
        foreach (var l in g.Links)
        {
            if (l.FromPort != Ports.Rack || l.ToPort != Ports.Rack) continue;
            if (!byId.TryGetValue(l.From, out var trigger) || trigger.Type != NodeTypes.RackTrigger) continue;
            if (!byId.TryGetValue(l.To, out var action) || action.Type != NodeTypes.RackAction) continue;
            var kind = trigger.RackTrigger ?? RackTriggers.Hotkey;
            if (!RackTriggers.All.Contains(kind)) continue;
            if (kind == RackTriggers.Hotkey && string.IsNullOrWhiteSpace(trigger.RackKeys)) continue;
            rules.Add(new RackRule
            {
                Id = l.Id,
                Name = action.Name,
                Trigger = kind,
                Keys = string.IsNullOrWhiteSpace(trigger.RackKeys) ? null : trigger.RackKeys.Trim(),
                Seconds = double.IsNaN(trigger.RackSeconds) ? 10 : Math.Clamp(trigger.RackSeconds, 0.5, 86400),
                Action = string.IsNullOrWhiteSpace(action.RackAction) ? HotkeyActions.ToggleMute : action.RackAction,
                Target = action.RackTarget,
            });
        }
        return rules;
    }
}
