namespace SoundSocket.Settings;

/// <summary>
/// The looks a scene can use. Each one is a set of colors and shapes, written by us. "classic" is the look
/// SoundSocket has always had. The others are beta until 3.0.0.
/// </summary>
public static class Skins
{
    public const string Classic = "classic";
    public static readonly string[] All = [Classic, "basic", "windows", "hardware", "techno"];

    /// <summary>Returns the skin name if it's one we know, otherwise the classic look.</summary>
    public static string Clean(string? name) => name != null && All.Contains(name) ? name : Classic;
}
