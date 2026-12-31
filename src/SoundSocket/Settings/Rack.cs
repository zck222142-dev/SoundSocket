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
/// One Rack rule: when its trigger fires, it runs one action (the same actions as keybinds).
/// Rules belong to the scene they were made in, like its pedals and keybinds.
/// </summary>
public sealed class RackRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>One of <see cref="RackTriggers"/>.</summary>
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
    /// <summary>Makes a saved or sent list safe to run: unknown triggers are dropped, numbers and names are kept in range.</summary>
    public static List<RackRule> Clean(IEnumerable<RackRule>? rules)
    {
        var result = new List<RackRule>();
        foreach (var r in rules ?? [])
        {
            if (r == null || !RackTriggers.All.Contains(r.Trigger)) continue;
            r.Id = string.IsNullOrWhiteSpace(r.Id) ? Guid.NewGuid().ToString("n")[..8] : r.Id.Trim();
            r.Name = (r.Name ?? "").Trim();
            if (r.Name.Length > 60) r.Name = r.Name[..60];
            r.Keys = string.IsNullOrWhiteSpace(r.Keys) ? null : r.Keys.Trim();
            r.Seconds = double.IsNaN(r.Seconds) ? 10 : Math.Clamp(r.Seconds, 0.5, 86400);
            r.Action = string.IsNullOrWhiteSpace(r.Action) ? HotkeyActions.ToggleMute : r.Action;
            result.Add(r);
        }
        return result;
    }
}
