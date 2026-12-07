namespace SoundSocket.Settings;

/// <summary>Everything SoundSocket saves. Stored as JSON in the user's config folder.</summary>
public sealed class AppSettings
{
    public GraphConfig Graph { get; set; } = GraphConfig.CreateDefault();

    /// <summary>Start SoundSocket when you log in.</summary>
    public bool AutoStart { get; set; }

    /// <summary>When started at login, don't open the window.</summary>
    public bool StartInBackground { get; set; } = true;

    /// <summary>Optional audio monitoring: sources with "Monitor" on are sent to this device.</summary>
    public bool MonitorEnabled { get; set; }
    public string? MonitorDeviceId { get; set; }

    public string? RecordingsFolder { get; set; }

    public bool CheckUpdatesOnStart { get; set; } = true;

    public int Port { get; set; } = 8417;

    public List<HotkeyBinding> Hotkeys { get; set; } =
    [
        new() { Keys = "Ctrl+Alt+R", Action = HotkeyActions.Record },
        new() { Keys = "Ctrl+Alt+F12", Action = HotkeyActions.Restart },
    ];

    /// <summary>Virtual devices (Linux only for now). Each name makes an output and a matching mic.</summary>
    public List<string> VirtualDevices { get; set; } = [];
}

public sealed class GraphConfig
{
    public List<NodeConfig> Nodes { get; set; } = [];
    public List<LinkConfig> Links { get; set; } = [];

    public static GraphConfig CreateDefault() => new()
    {
        Nodes =
        [
            new() { Id = "mic", Type = NodeTypes.Input, Name = "Microphone", X = 60, Y = 80 },
            new() { Id = "speakers", Type = NodeTypes.Output, Name = "Speakers", X = 520, Y = 80 },
        ],
    };
}

public static class NodeTypes
{
    // Sources (wire out only)
    public const string Input = "input";       // microphone / line in
    public const string Loopback = "loopback"; // everything playing on an output
    public const string App = "app";           // one app's audio (Windows 11)

    // Effect pedals (wire in and wire out)
    public const string Gate = "gate";
    public const string Eq = "eq";
    public const string Compressor = "compressor";
    public const string Limiter = "limiter";

    // Destinations (wire in only)
    public const string Output = "output";     // speakers / headphones / any output
    public const string Recorder = "recorder"; // writes a .wav file

    public static bool IsSource(string type) => type is Input or Loopback or App;
    public static bool IsEffect(string type) => type is Gate or Eq or Compressor or Limiter;
    public static bool IsSink(string type) => type is Output or Recorder;

    /// <summary>Has a socket on the right (wires can start here).</summary>
    public static bool HasOutput(string type) => IsSource(type) || IsEffect(type);

    /// <summary>Has a socket on the left (wires can end here).</summary>
    public static bool HasInput(string type) => IsEffect(type) || IsSink(type);
}

public sealed class NodeConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Type { get; set; } = NodeTypes.Input;
    public string Name { get; set; } = "";
    /// <summary>Device id (or app id for app nodes). Null = system default.</summary>
    public string? DeviceId { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double GainDb { get; set; }
    public bool Muted { get; set; }
    public bool Monitor { get; set; }
    /// <summary>Effect pedals only: footswitch off = audio passes through untouched.</summary>
    public bool Bypass { get; set; }
    /// <summary>Effect pedals only: the pedal's settings (only the part matching its type is used).</summary>
    public FxConfig Fx { get; set; } = new();
}

public sealed class LinkConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public double GainDb { get; set; }
    public bool Muted { get; set; }
}

public sealed class FxConfig
{
    public GateConfig Gate { get; set; } = new();
    public EqConfig Eq { get; set; } = new();
    public CompressorConfig Compressor { get; set; } = new();
    public LimiterConfig Limiter { get; set; } = new();
}

public sealed class LimiterConfig
{
    /// <summary>Audio never goes louder than this.</summary>
    public double CeilingDb { get; set; } = -1;
    public double ReleaseMs { get; set; } = 80;
}

public sealed class GateConfig
{
    public bool Enabled { get; set; }
    public double ThresholdDb { get; set; } = -45;
    public double AttackMs { get; set; } = 2;
    public double HoldMs { get; set; } = 120;
    public double ReleaseMs { get; set; } = 150;
    /// <summary>How quiet "closed" is. -80 = basically silent.</summary>
    public double RangeDb { get; set; } = -80;
}

public sealed class EqConfig
{
    public bool Enabled { get; set; }
    public List<EqBand> Bands { get; set; } =
    [
        new() { Type = EqBandTypes.HighPass, Freq = 80, Q = 0.707, Enabled = false },
        new() { Type = EqBandTypes.LowShelf, Freq = 120, Q = 0.707 },
        new() { Type = EqBandTypes.Peak, Freq = 400, Q = 1 },
        new() { Type = EqBandTypes.Peak, Freq = 1500, Q = 1 },
        new() { Type = EqBandTypes.Peak, Freq = 4000, Q = 1 },
        new() { Type = EqBandTypes.HighShelf, Freq = 9000, Q = 0.707 },
    ];
}

public static class EqBandTypes
{
    public const string Peak = "peak";
    public const string LowShelf = "lowshelf";
    public const string HighShelf = "highshelf";
    public const string LowPass = "lowpass";
    public const string HighPass = "highpass";
}

public sealed class EqBand
{
    public string Type { get; set; } = EqBandTypes.Peak;
    public double Freq { get; set; } = 1000;
    public double GainDb { get; set; }
    public double Q { get; set; } = 1;
    public bool Enabled { get; set; } = true;
}

public sealed class CompressorConfig
{
    public bool Enabled { get; set; }
    public double ThresholdDb { get; set; } = -18;
    public double Ratio { get; set; } = 3;
    public double AttackMs { get; set; } = 10;
    public double ReleaseMs { get; set; } = 150;
    public double MakeupDb { get; set; }
}

public sealed class HotkeyBinding
{
    /// <summary>Like "Ctrl+Alt+R" or "Ctrl+Shift+F5".</summary>
    public string Keys { get; set; } = "";
    public string Action { get; set; } = HotkeyActions.Record;
    /// <summary>Node or link id, for actions that need one.</summary>
    public string? Target { get; set; }
}

public static class HotkeyActions
{
    public const string Restart = "restart";        // restart audio engine
    public const string Record = "record";          // start/stop all recorders
    public const string ToggleMute = "mute";        // target = node id
    public const string ToggleMonitor = "monitor";  // target = node id
    public const string ToggleLink = "link";        // target = link id
    public const string ToggleBypass = "bypass";    // target = pedal node id
}
