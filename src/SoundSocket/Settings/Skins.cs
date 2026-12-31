using System.Text.RegularExpressions;

namespace SoundSocket.Settings;

/// <summary>
/// The looks a scene can use. Each one is a set of colors and shapes, written by us. "classic" is the look
/// SoundSocket has always had. "custom" uses colors the person picked. The others are beta until 3.0.0.
/// </summary>
public static class Skins
{
    public const string Classic = "classic";
    public const string Custom = "custom";
    public static readonly string[] All = [Classic, "basic", "windows", "hardware", "techno", Custom];

    /// <summary>The color slots a custom look can change, in the order the editor shows them.</summary>
    public static readonly string[] ColorKeys = ["bg", "panel", "panel2", "line", "text", "muted", "src", "dst", "accent", "danger", "ok"];

    private static readonly Regex Hex = new("^#[0-9a-fA-F]{6}$");

    /// <summary>Returns the skin name if it's one we know, otherwise the classic look.</summary>
    public static string Clean(string? name) => name != null && All.Contains(name) ? name : Classic;

    /// <summary>Keeps only known color slots with a #rrggbb value. Anything else is dropped.</summary>
    public static Dictionary<string, string> CleanColors(Dictionary<string, string>? colors)
    {
        var result = new Dictionary<string, string>();
        if (colors == null) return result;
        foreach (var key in ColorKeys)
            if (colors.TryGetValue(key, out var value) && value != null && Hex.IsMatch(value))
                result[key] = value.ToLowerInvariant();
        return result;
    }
}
