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

    /// <summary>Windows: show the mic plug-in (the backup to VB-Cable) in Settings and node choices.</summary>
    public bool MicPluginEnabled { get; set; }

    /// <summary>The scene that is running now (its file in the scenes folder).</summary>
    public string? CurrentScene { get; set; }

    /// <summary>A MIDI controller (knobs, faders, pads) mapped to volumes and actions.</summary>
    public MidiConfig Midi { get; set; } = new();

    /// <summary>The setup wizard has been run (or the user skipped it).</summary>
    public bool SetupDone { get; set; }
    /// <summary>The look new scenes start with. "Set as global" changes it.</summary>
    public string DefaultSkin { get; set; } = Skins.Classic;
    /// <summary>The custom colors new scenes start with, when DefaultSkin is custom.</summary>
    public Dictionary<string, string> DefaultCustomColors { get; set; } = new();

    /// <summary>Tray menu / hotkey: silence every output at once.</summary>
    public bool MuteAll { get; set; }

    /// <summary>Show a short pop-up on screen when a keybind (or MIDI button) does something (Windows).</summary>
    public bool KeybindNotifications { get; set; }

    /// <summary>Open the edit/settings panel as a window in the middle of the screen instead of on the right.</summary>
    public bool PanelsInMiddle { get; set; }

    /// <summary>Snap nodes to the canvas grid when dragging.</summary>
    public bool SnapToGrid { get; set; }
    public int GridSize { get; set; } = 22;
}

public sealed class GraphConfig
{
    public List<NodeConfig> Nodes { get; set; } = [];
    public List<LinkConfig> Links { get; set; } = [];
    /// <summary>Bend points wires can pass through. Wires sharing two points in a row are drawn as one bus.</summary>
    public List<BendPoint> Points { get; set; } = [];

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
    public const string Soundboard = "soundboard"; // plays your sound clips

    // Effect pedals (wire in and wire out)
    public const string Gate = "gate";
    public const string Eq = "eq";
    public const string Compressor = "compressor";
    public const string Limiter = "limiter";
    public const string Denoise = "denoise";   // noise suppression
    public const string Ducker = "ducker";     // lowers its input while the trigger input is loud
    public const string EchoCancel = "echocancel"; // removes the speakers' sound from the mic (second input: speakers)
    public const string Stereo = "stereo";     // mono / swap / pan / width
    public const string Delay = "delay";       // echo, or a plain delay for syncing
    public const string Reverb = "reverb";
    public const string DeEsser = "deesser";
    public const string Pitch = "pitch";       // pitch shifter / voice changer
    public const string Leveler = "leveler";   // auto-gain
    public const string Modulation = "modulation"; // chorus / flanger / phaser
    public const string Distortion = "distortion"; // overdrive / fuzz / bitcrusher / radio
    public const string Gain = "gain";         // gain / mixer
    public const string Spectrum = "spectrum"; // spectrum analyzer (passes audio through)
    public const string Switch = "switch";     // on/off switch (hotkey toggles)
    public const string Fader = "fader";       // slider 0–100% (hotkeys move it)

    // Rack (beta): blocks wired to each other on the canvas. A trigger starts a chain of exec wires;
    // bool and number wires carry values into logic and math blocks. Audio never uses these.
    public const string RackKey = "rack-key";           // trigger: a key press (exec out)
    public const string RackTimer = "rack-timer";       // trigger: every few seconds (exec out)
    public const string RackMute = "rack-mute";         // action: mute / unmute the target
    public const string RackBypass = "rack-bypass";     // action: pedal on / bypass the target
    public const string RackSwitch = "rack-switch";     // action: switch the target on / off
    public const string RackRecord = "rack-record";     // action: start / stop recording
    public const string RackFaderUp = "rack-faderup";   // action: slider up a step
    public const string RackFaderDown = "rack-faderdown"; // action: slider down a step
    public const string RackSetSlider = "rack-setslider"; // action: set the target slider to a number
    public const string RackAnd = "rack-and";           // logic: true when both bool inputs are true
    public const string RackOr = "rack-or";             // logic: true when either bool input is true
    public const string RackNot = "rack-not";           // logic: the opposite of its bool input
    public const string RackGate = "rack-gate";         // logic: passes the exec chain only while its cond is true
    public const string RackPedalOn = "rack-pedalon";   // logic source: true while the target pedal is on
    public const string RackCompare = "rack-compare";   // math: compares two numbers, gives a bool
    public const string RackCounter = "rack-counter";   // math: a number that goes up on each exec
    public const string RackNumber = "rack-number";     // math: a fixed number (set in Edit)
    public const string RackDelay = "rack-delay";       // timing: waits, then runs the chain after it (seconds in Edit)
    public const string RackRepeat = "rack-repeat";     // timing: runs the chain several times, with a gap (times and seconds in Edit)

    public static bool IsRackTrigger(string type) => type is RackKey or RackTimer;
    public static bool IsRackAction(string type) => type is RackMute or RackBypass or RackSwitch or RackRecord or RackFaderUp or RackFaderDown or RackSetSlider;
    public static bool IsRack(string type) => RackOutput(type) != null || RackInputs(type).Count > 0 || IsRackAction(type);

    /// <summary>The one output socket of a Rack block, as a Ports value (null: it has none).</summary>
    public static string? RackOutput(string type) => type switch
    {
        RackKey or RackTimer or RackGate or RackDelay or RackRepeat => Ports.Exec,
        RackAnd or RackOr or RackNot or RackPedalOn or RackCompare => Ports.Bool,
        RackCounter or RackNumber => Ports.Num,
        _ => null,
    };

    /// <summary>The input sockets of a Rack block: socket name to the Ports value it accepts.</summary>
    public static Dictionary<string, string> RackInputs(string type)
    {
        var d = new Dictionary<string, string>();
        switch (type)
        {
            case RackMute or RackBypass or RackSwitch or RackRecord or RackFaderUp or RackFaderDown:
                d["in"] = Ports.Exec; break;
            case RackSetSlider:
                d["in"] = Ports.Exec; d["value"] = Ports.Num; break;
            case RackGate:
                d["in"] = Ports.Exec; d["cond"] = Ports.Bool; break;
            case RackDelay or RackRepeat:
                d["in"] = Ports.Exec; break;
            case RackAnd or RackOr:
                d["a"] = Ports.Bool; d["b"] = Ports.Bool; break;
            case RackNot:
                d["a"] = Ports.Bool; break;
            case RackCompare:
                d["a"] = Ports.Num; d["b"] = Ports.Num; break;
            case RackCounter:
                d["inc"] = Ports.Exec; d["reset"] = Ports.Exec; break;
        }
        return d;
    }

    /// <summary>
    /// The control sockets on a pedal, which a Rack block can drive: Mute and Bypass take true/false, Level takes a number.
    /// Each sits at a fixed height on the left edge (see PedalControlOrder). Empty for a Rack block.
    /// </summary>
    public static Dictionary<string, string> PedalInputs(string type)
    {
        var d = new Dictionary<string, string>();
        if (IsRack(type)) return d;
        d["mute"] = Ports.Bool;
        if (IsEffect(type)) d["bypass"] = Ports.Bool;
        if (type == Fader) d["level"] = Ports.Num;
        return d;
    }
    /// <summary>The order the pedal control sockets stack in, top to bottom.</summary>
    public static readonly string[] PedalControlOrder = { "mute", "bypass", "level" };

    /// <summary>The keybind action an action block runs (null for a non-Rack type, or one that does its own work).</summary>
    public static string? RackActionOf(string type) => type switch
    {
        RackMute => HotkeyActions.ToggleMute,
        RackBypass => HotkeyActions.ToggleBypass,
        RackSwitch => HotkeyActions.ToggleSwitch,
        RackRecord => HotkeyActions.Record,
        RackFaderUp => HotkeyActions.FaderUp,
        RackFaderDown => HotkeyActions.FaderDown,
        _ => null,
    };

    // Destinations (wire in only)
    public const string Output = "output";     // speakers / headphones / any output
    public const string Recorder = "recorder"; // writes a .wav file
    public const string Replay = "replay";     // keeps the last few seconds; a hotkey saves them
    public const string MicSend = "micsend";   // "Send to Discord mic"

    // Not audio: a sticky note, and a labelled box around a group of nodes
    public const string Note = "note";
    public const string Group = "group";

    public static bool IsSource(string type) => type is Input or Loopback or App or Soundboard;
    public static bool IsEffect(string type) =>
        type is Gate or Eq or Compressor or Limiter or Denoise or Ducker or Stereo or Delay
            or Reverb or DeEsser or Pitch or Leveler or Modulation or Distortion or Gain or Spectrum
            or Switch or Fader or EchoCancel;

    /// <summary>Pedals with a second input socket ("side"): the Ducker's trigger, the echo canceller's speakers.</summary>
    public static bool HasSideInput(string type) => type is Ducker or EchoCancel;
    public static bool IsSink(string type) => type is Output or Recorder or MicSend or Replay;
    public static bool IsNote(string type) => type == Note;
    /// <summary>Notes and group boxes: on the canvas only, never part of the audio.</summary>
    public static bool IsDecoration(string type) => type is Note or Group;

    /// <summary>Has a socket on the right (wires can start here).</summary>
    /// An Instant replay has one too: it plays back what you grabbed and trimmed.
    public static bool HasOutput(string type) => IsSource(type) || IsEffect(type) || type == Replay;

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
    /// <summary>Rack key block: the keys. Rack timer block: the interval in seconds.</summary>
    public string? RackKeys { get; set; }
    public double RackSeconds { get; set; } = 10;
    /// <summary>Rack number block: the number. Rack compare block: its operator (see RackCompareOps).</summary>
    public double RackValue { get; set; }
    public string? RackOp { get; set; }
    /// <summary>Rack action blocks: the node they act on (if the action needs one).</summary>
    public string? RackTarget { get; set; }
    /// <summary>Paint color (CSS color like "#e53e3e"), or null for the normal look.</summary>
    public string? Color { get; set; }
    /// <summary>Notes only: the text.</summary>
    public string? Text { get; set; }
    /// <summary>The device's name when it was picked, so a shared setup can find it on another PC.</summary>
    public string? DeviceName { get; set; }
    /// <summary>Group boxes only: size.</summary>
    public double? Width { get; set; }
    public double? Height { get; set; }
    /// <summary>Soundboard only: its clips.</summary>
    public List<ClipConfig>? Clips { get; set; }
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
    /// <summary>Paint color for the wire, or null for the normal look.</summary>
    public string? Color { get; set; }
    /// <summary>Which socket on the receiving node: null = the normal input, "side" = a Ducker's trigger.</summary>
    public string? ToPort { get; set; }
    /// <summary>Which socket on the sending node: null = the normal output, "out2" = a flip/flop Switch's second output.</summary>
    public string? FromPort { get; set; }
    /// <summary>Bend point ids the wire passes through, in order (only changes how it's drawn).</summary>
    public List<string>? Via { get; set; }
}

/// <summary>A dot on the canvas that wires can be steered through. Purely visual.</summary>
public sealed class BendPoint
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public double X { get; set; }
    public double Y { get; set; }
}

public static class Ports
{
    /// <summary>The second output of a Switch in flip/flop mode.</summary>
    public const string Out2 = "out2";
    public const string Side = "side";
    // Rack blocks: the kinds of wire between them. Audio never uses these.
    public const string Exec = "exec";   // runs the next block in a chain
    public const string Bool = "bool";   // true / false
    public const string Num = "num";     // a number
}

public sealed class FxConfig
{
    public GateConfig Gate { get; set; } = new();
    public EqConfig Eq { get; set; } = new();
    public CompressorConfig Compressor { get; set; } = new();
    public LimiterConfig Limiter { get; set; } = new();
    public DenoiseConfig Denoise { get; set; } = new();
    public DuckerConfig Ducker { get; set; } = new();
    public StereoConfig Stereo { get; set; } = new();
    public DelayConfig Delay { get; set; } = new();
    public ReverbConfig Reverb { get; set; } = new();
    public DeEsserConfig DeEsser { get; set; } = new();
    public PitchConfig Pitch { get; set; } = new();
    public LevelerConfig Leveler { get; set; } = new();
    public ModulationConfig Modulation { get; set; } = new();
    public DistortionConfig Distortion { get; set; } = new();
    public GainConfig Gain { get; set; } = new();
    public SwitchConfig Switch { get; set; } = new();
    public ReplayConfig Replay { get; set; } = new();
    public EchoConfig Echo { get; set; } = new();
    public FaderConfig Fader { get; set; } = new();
}

public static class SwitchModes
{
    /// <summary>Two outputs: the hotkey swaps the sound between Out 1 and Out 2. On = Out 1.</summary>
    public const string FlipFlop = "flipflop";
    public const string Toggle = "toggle";       // press = on/off
    public const string HoldToTalk = "hold-talk"; // silent unless the key is held (push-to-talk)
    public const string HoldToMute = "hold-mute"; // passes unless the key is held (push-to-mute)
}

public sealed class SwitchConfig
{
    public string Mode { get; set; } = SwitchModes.Toggle;
    /// <summary>On = audio passes through. Off = silent.</summary>
    public bool On { get; set; } = true;
    /// <summary>Fade time when switching, so there's no click.</summary>
    public double FadeMs { get; set; } = 15;
}

public sealed class FaderConfig
{
    /// <summary>0..1 (0% to 100%).</summary>
    public double Level { get; set; } = 1;
    /// <summary>Where "toggle" returns to when coming back from silent.</summary>
    public double LastLevel { get; set; } = 1;
    /// <summary>How much one "up"/"down" hotkey press moves it (0..1).</summary>
    public double Step { get; set; } = 0.1;
    /// <summary>How long it takes to glide to a new level.</summary>
    public double GlideMs { get; set; } = 150;
}

public sealed class ReverbConfig
{
    public double RoomSize { get; set; } = 0.6;  // 0..1
    public double Damping { get; set; } = 0.5;   // 0..1, higher = darker
    public double Mix { get; set; } = 0.3;       // 0..1 reverb level
    public double Width { get; set; } = 1;       // 0..1 stereo width of the reverb
}

public sealed class DeEsserConfig
{
    public double FreqHz { get; set; } = 6000;     // where "sss" lives
    public double ThresholdDb { get; set; } = -30;
    public double AmountDb { get; set; } = -10;    // most it turns down
}

public sealed class PitchConfig
{
    public double Semitones { get; set; }          // -12..+12
    public double Mix { get; set; } = 1;           // 0..1
    public bool Robot { get; set; }                // robot voice (ring modulation)
}

public sealed class LevelerConfig
{
    public double TargetDb { get; set; } = -18;    // level it aims for
    public double MaxBoostDb { get; set; } = 12;   // most it will turn quiet audio up
    public double SpeedMs { get; set; } = 800;     // how quickly it adjusts
}

public static class ModulationModes
{
    public const string Chorus = "chorus";
    public const string Flanger = "flanger";
    public const string Phaser = "phaser";
}

public sealed class ModulationConfig
{
    public string Mode { get; set; } = ModulationModes.Chorus;
    public double RateHz { get; set; } = 0.8;
    public double Depth { get; set; } = 0.5;       // 0..1
    public double Mix { get; set; } = 0.5;         // 0..1
    public double Feedback { get; set; } = 0.3;    // 0..0.9 (flanger, phaser)
}

public static class DistortionModes
{
    public const string Overdrive = "overdrive";
    public const string Fuzz = "fuzz";
    public const string Bitcrush = "bitcrush";
    public const string Radio = "radio";
}

public sealed class DistortionConfig
{
    public string Mode { get; set; } = DistortionModes.Overdrive;
    public double DriveDb { get; set; } = 12;      // 0..40
    public double ToneHz { get; set; } = 6000;     // high cut
    public double LevelDb { get; set; } = -6;      // output level
    public double Mix { get; set; } = 1;           // 0..1
    public int Bits { get; set; } = 8;             // bitcrush: 2..16
    public int Downsample { get; set; } = 4;       // bitcrush: 1..32
}

public sealed class GainConfig
{
    public double GainDb { get; set; }             // -40..+24
    public bool InvertPhase { get; set; }
}

public sealed class DenoiseConfig
{
    /// <summary>How hard to push the noise down. 1 = normal.</summary>
    public double Amount { get; set; } = 1;
    /// <summary>The most it will turn noise down by.</summary>
    public double ReductionDb { get; set; } = -20;
    /// <summary>Which noise remover: basic (classic), nsnet2 (Microsoft's AI) or socketai (ours, coming later).</summary>
    public string Engine { get; set; } = NoiseEngines.Basic;
    /// <summary>AI engines: the most they turn noise down by.</summary>
    public double AiReductionDb { get; set; } = -60;
}

public static class NoiseEngines
{
    public const string Basic = "basic";
    public const string Nsnet2 = "nsnet2";
    /// <summary>SSNS-1: SoundSocket's own model (the "Socket.AI" project).</summary>
    public const string Ssns1 = "ssns1";
    /// <summary>SSNS-2: fuller voice than SSNS-1, as much noise removal as NSNet2.</summary>
    public const string Ssns2 = "ssns2";
    /// <summary>The placeholder name before SSNS-1 existed; old settings with it become SSNS-1.</summary>
    public const string SocketAi = "socketai";
    public static bool IsAi(string? e) => e is Nsnet2 or Ssns1 or Ssns2;
}

public sealed class DuckerConfig
{
    /// <summary>How loud the trigger (e.g. your mic) must be to start ducking.</summary>
    public double ThresholdDb { get; set; } = -40;
    /// <summary>How much to turn the main input down while ducking.</summary>
    public double AmountDb { get; set; } = -15;
    public double AttackMs { get; set; } = 40;
    public double HoldMs { get; set; } = 400;
    public double ReleaseMs { get; set; } = 700;
}

public static class StereoModes
{
    public const string Stereo = "stereo";
    public const string Mono = "mono";
    public const string LeftOnly = "left";   // use the left channel on both sides (mic only on left)
    public const string RightOnly = "right";
    public const string Swap = "swap";
}

public sealed class StereoConfig
{
    public string Mode { get; set; } = StereoModes.Stereo;
    /// <summary>-1 = full left, 0 = center, 1 = full right.</summary>
    public double Pan { get; set; }
    /// <summary>0 = mono, 1 = normal, 2 = extra wide.</summary>
    public double Width { get; set; } = 1;
}

public sealed class DelayConfig
{
    public double TimeMs { get; set; } = 300;
    /// <summary>0..0.95: how much of each echo feeds the next one.</summary>
    public double Feedback { get; set; } = 0.35;
    /// <summary>0..1: echo level.</summary>
    public double Mix { get; set; } = 0.35;
    /// <summary>Only the delayed sound, no echo (for lining audio up with video).</summary>
    public bool DelayOnly { get; set; }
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

    // ---- Expert mode (ignored when Expert is off) ----
    public bool Expert { get; set; }
    /// <summary>How far below the threshold it has to drop before closing (stops chattering).</summary>
    public double HysteresisDb { get; set; } = 4;
    /// <summary>The gate only listens above this (0 = off). Stops low rumble from opening it.</summary>
    public double SidechainLowCutHz { get; set; }
    /// <summary>The gate only listens below this (0 = off). Stops hiss from opening it.</summary>
    public double SidechainHighCutHz { get; set; }
    /// <summary>Opens a little early so the start of words isn't cut (adds this much delay).</summary>
    public double LookaheadMs { get; set; }
}

public sealed class EqConfig
{
    public bool Enabled { get; set; }
    /// <summary>Expert mode: the graph editor, plus slopes, channels, dynamic bands, solo and output gain.</summary>
    public bool Expert { get; set; }
    public double OutputDb { get; set; }
    public const int MaxBands = 24;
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
    public const string Notch = "notch";
    public const string BandPass = "bandpass";

    public static readonly string[] All = [Peak, LowShelf, HighShelf, LowPass, HighPass, Notch, BandPass];
    public static bool IsCut(string t) => t is LowPass or HighPass;
}

/// <summary>Which part of the stereo sound an EQ band changes.</summary>
public static class EqChannels
{
    public const string Stereo = "stereo", Left = "left", Right = "right", Mid = "mid", Side = "side";
    public static readonly string[] All = [Stereo, Left, Right, Mid, Side];
}

public sealed class EqBand
{
    public string Type { get; set; } = EqBandTypes.Peak;
    public double Freq { get; set; } = 1000;
    public double GainDb { get; set; }
    public double Q { get; set; } = 1;
    public bool Enabled { get; set; } = true;

    // ---- Expert mode ----
    /// <summary>Low/high cut steepness in dB per octave: 6, 12, 18, 24, 36 or 48.</summary>
    public int Slope { get; set; } = 12;
    public string Channel { get; set; } = EqChannels.Stereo;
    /// <summary>Dynamic band: only moves toward its gain while this frequency range is louder than the threshold.</summary>
    public bool Dynamic { get; set; }
    public double ThresholdDb { get; set; } = -30;
    public double AttackMs { get; set; } = 10;
    public double ReleaseMs { get; set; } = 150;
    /// <summary>Listen to just this band's frequencies.</summary>
    public bool Solo { get; set; }

    public static readonly int[] Slopes = [6, 12, 18, 24, 36, 48];
}

public sealed class CompressorConfig
{
    public bool Enabled { get; set; }
    public double ThresholdDb { get; set; } = -18;
    public double Ratio { get; set; } = 3;
    public double AttackMs { get; set; } = 10;
    public double ReleaseMs { get; set; } = 150;
    public double MakeupDb { get; set; }

    // ---- Expert mode (ignored when Expert is off) ----
    public bool Expert { get; set; }
    /// <summary>Soft knee width: 0 = hard. Wider = gentler start.</summary>
    public double KneeDb { get; set; }
    /// <summary>"peak" reacts to every peak; "rms" follows average loudness (smoother).</summary>
    public string Detection { get; set; } = CompressorDetection.Peak;
    /// <summary>Ignore bass below this when deciding how much to compress (0 = off).</summary>
    public double SidechainLowCutHz { get; set; }
    public double LookaheadMs { get; set; }
    /// <summary>0..1: blend of untouched and compressed sound ("parallel compression").</summary>
    public double Mix { get; set; } = 1;
    public bool AutoMakeup { get; set; }
}

public static class CompressorDetection
{
    public const string Peak = "peak", Rms = "rms";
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
    public const string RunRack = "rack";           // target = a Rack key block: runs the chain wired from it
    public const string ToggleLink = "link";        // target = link id
    public const string ToggleBypass = "bypass";    // target = pedal node id
    public const string ToggleSwitch = "switch";    // target = switch pedal (or slider: silent/back)
    public const string FaderUp = "faderup";        // target = slider pedal
    public const string FaderDown = "faderdown";    // target = slider pedal
    public const string PushToTalk = "ptt";         // hold: target = switch pedal (held = on)
    public const string PushToMute = "ptm";         // hold: target = switch pedal (held = off)
    public const string Clip = "clip";              // target = "soundboardNodeId/clipId"
    public const string StopClips = "stopclips";    // target = soundboard node id
    public const string MuteAll = "muteall";        // silence every output
    public const string SaveReplay = "replay";      // target = an Instant replay node (or empty for all)
    public const string PlayReplay = "playreplay";  // target = an Instant replay node: play the trimmed take out of its socket
    public const string StopReplay = "stopreplay";  // target = an Instant replay node
}

/// <summary>Echo canceller pedal.</summary>
public sealed class EchoConfig
{
    /// <summary>The longest echo delay it can remove (ms). Longer uses more CPU.</summary>
    public int MaxDelayMs { get; set; } = 250;
    /// <summary>0..1: how hard the clean-up stage turns down leftover echo.</summary>
    public double Suppression { get; set; } = 0.5;
    public static readonly int[] Choices = [100, 250, 500];
}

/// <summary>Instant replay node.</summary>
public sealed class ReplayConfig
{
    /// <summary>How much it keeps (seconds). 5 minutes of stereo is about 55 MB of memory.</summary>
    public int Seconds { get; set; } = 60;
    public static readonly int[] Choices = [15, 30, 60, 120, 300];
}

public sealed class MidiConfig
{
    public bool Enabled { get; set; }
    /// <summary>Controller name, or null for the first one found.</summary>
    public string? Device { get; set; }
    public List<MidiMapping> Mappings { get; set; } = [];
}

/// <summary>One knob, fader, pad or button on the controller and what it does.</summary>
public sealed class MidiMapping
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    /// <summary>"cc" (knobs, faders, many buttons) or "note" (pads, keys).</summary>
    public string Kind { get; set; } = MidiKinds.Cc;
    /// <summary>MIDI channel 0–15, or -1 for any.</summary>
    public int Channel { get; set; } = -1;
    /// <summary>CC number or note number, or -1 when not learned yet.</summary>
    public int Number { get; set; } = -1;
    /// <summary>A MidiActions value (knobs) or any HotkeyActions value (buttons).</summary>
    public string Action { get; set; } = MidiActions.NodeVolume;
    public string? Target { get; set; }
}

public static class MidiKinds
{
    public const string Cc = "cc", Note = "note";
}

/// <summary>What a knob or fader can control (buttons use the hotkey actions).</summary>
public static class MidiActions
{
    public const string NodeVolume = "nodevolume";   // target = node id
    public const string LinkVolume = "linkvolume";   // target = wire id
    public const string FaderLevel = "faderlevel";   // target = Slider pedal id
    public static bool IsContinuous(string? a) => a is NodeVolume or LinkVolume or FaderLevel;
}

public sealed class ClipConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "Sound";
    /// <summary>File name in the sounds folder (a .wav SoundSocket made from your file).</summary>
    public string File { get; set; } = "";
    public double VolumeDb { get; set; }
}

