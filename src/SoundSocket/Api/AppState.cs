using SoundSocket.Audio;
using SoundSocket.Engine;
using SoundSocket.Platform;
using SoundSocket.Settings;
using SoundSocket.Update;

namespace SoundSocket.Api;

/// <summary>Holds the current settings and ties the engine, hotkeys and auto start together.</summary>
public sealed class AppState : IDisposable
{
    private readonly object _lock = new();
    private readonly SettingsStore _store;
    private AppSettings _settings;
    private Timer? _watchdog;
    private string _defaultSignature = "";
    private string _deviceSignature = "";

    public IAudioBackend Backend { get; }
    public AudioEngine Engine { get; }
    public Updater Updater { get; } = new();
    public IHotkeyService Hotkeys { get; }
    public List<string> HotkeyProblems { get; private set; } = [];
    public List<string> VirtualDeviceProblems { get; private set; } = [];
    public string Url { get; }

    /// <summary>Goes up every time settings change, so the window knows to reload them.</summary>
    public int Revision { get; private set; }

    public AppState(SettingsStore store, AppSettings settings, IAudioBackend backend)
    {
        _store = store;
        _settings = settings;
        Backend = backend;
        Engine = new AudioEngine(backend);
        Engine.RestartRequested += () => { Log.Info("A device changed. Restarting engine."); RestartEngine(); };
        Hotkeys = HotkeyServiceFactory.Create(b => RunAction(b.Action, b.Target), (b, down) => Hold(b.Action, b.Target, down));
        Url = $"http://127.0.0.1:{settings.Port}/";
    }

    public AppSettings Settings
    {
        get { lock (_lock) return SettingsStore.Clone(_settings); }
    }

    public void Start()
    {
        lock (_lock)
        {
            VirtualDeviceProblems = Backend.EnsureVirtualDevices(_settings.VirtualDevices).ToList();
            Engine.Start(_settings);
            HotkeyProblems = Hotkeys.Apply(_settings.Hotkeys).ToList();
            AutoStart.Apply(_settings.AutoStart);
            _deviceSignature = DeviceSignature();
            _defaultSignature = DefaultSignature();
            SoundStore.CleanUp(_settings.Graph.Nodes.Where(n => n.Clips != null).SelectMany(n => n.Clips!).Select(c => c.File));
        }
        // Every few seconds: if something failed to open and the device list changed
        // (e.g. headset plugged back in), restart so it comes back on its own.
        _watchdog = new Timer(_ => Watchdog(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public void Update(AppSettings incoming)
    {
        incoming = SettingsStore.Normalize(incoming);
        lock (_lock)
        {
            var old = _settings;
            incoming.Port = old.Port; // port changes need a restart; set it in the file
            _settings = incoming;
            Revision++;
            _store.Save(incoming);

            if (!old.VirtualDevices.SequenceEqual(incoming.VirtualDevices))
            {
                foreach (var removed in old.VirtualDevices.Except(incoming.VirtualDevices))
                    try { Backend.RemoveVirtualDevice(removed); } catch (Exception e) { Log.Warn(e.Message); }
                VirtualDeviceProblems = Backend.EnsureVirtualDevices(incoming.VirtualDevices).ToList();
            }

            Engine.Apply(incoming);

            if (!SameHotkeys(old.Hotkeys, incoming.Hotkeys))
                HotkeyProblems = Hotkeys.Apply(incoming.Hotkeys).ToList();

            if (old.AutoStart != incoming.AutoStart) AutoStart.Apply(incoming.AutoStart);
        }
    }

    public void RestartEngine()
    {
        lock (_lock)
        {
            Engine.Start(_settings);
            _deviceSignature = DeviceSignature();
            _defaultSignature = DefaultSignature();
        }
    }

    /// <summary>Runs a hotkey / button action. Returns a short message for the user.</summary>
    public string RunAction(string action, string? target)
    {
        switch (action)
        {
            case HotkeyActions.Restart:
                RestartEngine();
                return "Audio engine restarted.";

            case HotkeyActions.Record:
                if (!Engine.HasRecorder) return "Add a Recorder node and wire something into it first.";
                var files = Engine.SetRecording(!Engine.IsRecording);
                return Engine.IsRecording ? $"Recording ({files.Count} file{(files.Count == 1 ? "" : "s")})." : "Recording saved.";

            case HotkeyActions.ToggleMute:
            case HotkeyActions.ToggleMonitor:
            case HotkeyActions.ToggleLink:
            case HotkeyActions.Scene:
            {
                var st = Settings;
                var scene = st.Scenes.FirstOrDefault(x => x.Id == target);
                if (scene == null) return "That scene doesn't exist anymore.";
                scene.ApplyTo(st.Graph);
                st.ActiveScene = scene.Id;
                Update(st);
                return $"Scene: {scene.Name}";
            }

            case HotkeyActions.Clip:
            {
                var parts = (target ?? "").Split('/', 2);
                if (parts.Length != 2) return "Pick a sound.";
                var st = Settings;
                var board = st.Graph.Nodes.FirstOrDefault(n => n.Id == parts[0] && n.Type == NodeTypes.Soundboard);
                var clip = board?.Clips?.FirstOrDefault(c => c.Id == parts[1]);
                if (board == null || clip == null) return "That sound doesn't exist anymore.";
                var data = SoundStore.Load(clip.File);
                if (data == null) return $"Couldn't load \"{clip.Name}\".";
                return Engine.PlayClip(board.Id, clip.Id, data, Dsp.Db.ToGain(clip.VolumeDb))
                    ? $"▶ {clip.Name}" : "That soundboard isn't running. Restart the engine.";
            }

            case HotkeyActions.StopClips:
                Engine.StopClips(target ?? "");
                return "Sounds stopped.";

            case HotkeyActions.MuteAll:
            {
                var st = Settings;
                st.MuteAll = !st.MuteAll;
                Update(st);
                return st.MuteAll ? "Everything muted." : "Unmuted.";
            }

            case HotkeyActions.PushToTalk:
            case HotkeyActions.PushToMute:
                return Hold(action, target, true); // a plain press (e.g. from a button) = pressed

            case HotkeyActions.ToggleBypass:
            case HotkeyActions.ToggleSwitch:
            case HotkeyActions.FaderUp:
            case HotkeyActions.FaderDown:
                var s = Settings;
                if (action == HotkeyActions.ToggleLink)
                {
                    var link = s.Graph.Links.FirstOrDefault(l => l.Id == target);
                    if (link == null) return "That wire doesn't exist anymore.";
                    link.Muted = !link.Muted;
                    Update(s);
                    return link.Muted ? "Wire muted." : "Wire unmuted.";
                }
                var node = s.Graph.Nodes.FirstOrDefault(n => n.Id == target);
                if (node == null) return "That node doesn't exist anymore.";
                if (action == HotkeyActions.ToggleSwitch && node.Type == NodeTypes.Switch)
                {
                    node.Fx.Switch.On = !node.Fx.Switch.On;
                    Update(s);
                    return $"{node.Name}: {(node.Fx.Switch.On ? "on (audio passes)" : "off (silent)")}";
                }
                if (node.Type == NodeTypes.Fader && action is HotkeyActions.ToggleSwitch or HotkeyActions.FaderUp or HotkeyActions.FaderDown)
                {
                    var f = node.Fx.Fader;
                    if (action == HotkeyActions.ToggleSwitch)
                    {
                        if (f.Level > 0.001) { f.LastLevel = f.Level; f.Level = 0; }
                        else f.Level = f.LastLevel > 0.001 ? f.LastLevel : 1;
                    }
                    else
                    {
                        double step = Math.Clamp(f.Step, 0.01, 1) * (action == HotkeyActions.FaderUp ? 1 : -1);
                        f.Level = Math.Round(Math.Clamp(f.Level + step, 0, 1), 3);
                        if (f.Level > 0.001) f.LastLevel = f.Level;
                    }
                    Update(s);
                    return $"{node.Name}: {Math.Round(f.Level * 100)}%";
                }
                if (action is HotkeyActions.ToggleSwitch or HotkeyActions.FaderUp or HotkeyActions.FaderDown)
                    return "That hotkey needs a Switch or Slider pedal.";
                if (action == HotkeyActions.ToggleBypass)
                {
                    if (!NodeTypes.IsEffect(node.Type)) return "That isn't a pedal.";
                    node.Bypass = !node.Bypass;
                    Update(s);
                    return $"{node.Name}: {(node.Bypass ? "bypassed" : "on")}";
                }
                if (action == HotkeyActions.ToggleMute) node.Muted = !node.Muted;
                else node.Monitor = !node.Monitor;
                Update(s);
                return action == HotkeyActions.ToggleMute
                    ? $"{node.Name}: {(node.Muted ? "muted" : "unmuted")}"
                    : $"{node.Name}: monitor {(node.Monitor ? "on" : "off")}";

            default:
                return $"Unknown action \"{action}\".";
        }
    }

    /// <summary>Push-to-talk / push-to-mute: key held down or let go.</summary>
    public string Hold(string action, string? target, bool down)
    {
        var s = Settings;
        var node = s.Graph.Nodes.FirstOrDefault(n => n.Id == target && n.Type == NodeTypes.Switch);
        if (node == null) return "Pick a Switch pedal.";
        bool on = action == HotkeyActions.PushToTalk ? down : !down;
        if (node.Fx.Switch.On == on) return "";
        node.Fx.Switch.On = on;
        Update(s);
        return $"{node.Name}: {(on ? "on" : "off")}";
    }

    private void Watchdog()
    {
        try
        {
            // Windows switched the default speakers/headset or mic (e.g. a headset was plugged in):
            // nodes set to "default" would keep playing on the old one, so restart onto the new one.
            var defaults = DefaultSignature();
            if (defaults != _defaultSignature)
            {
                _defaultSignature = defaults;
                if (UsesDefaultDevice(Settings))
                {
                    Log.Info("Default audio device changed. Restarting engine.");
                    RestartEngine();
                    return;
                }
            }
            if (Engine.NodeErrors.Count == 0) return;
            var sig = DeviceSignature();
            if (sig != _deviceSignature)
            {
                Log.Info("Device list changed. Restarting engine.");
                RestartEngine();
            }
        }
        catch (Exception e) { Log.Warn($"Watchdog: {e.Message}"); }
    }

    private string DeviceSignature()
    {
        try
        {
            return string.Join("|", Backend.GetInputs().Select(d => d.Id))
                 + "#" + string.Join("|", Backend.GetOutputs().Select(d => d.Id))
                 + "#" + string.Join("|", Backend.GetApps().Select(a => a.Id))
                 + "#" + AppTargetsRunning();
        }
        catch { return ""; }
    }

    /// <summary>
    /// Whether each captured app is running. Apps minimized to the tray (Discord often is) have no
    /// window, so they're missing from the app list; this still notices them opening.
    /// </summary>
    private string AppTargetsRunning()
    {
        if (!OperatingSystem.IsWindows()) return "";
        List<string> ids;
        lock (_lock) ids = _settings.Graph.Nodes.Where(n => n.Type == NodeTypes.App && !string.IsNullOrEmpty(n.DeviceId)).Select(n => n.DeviceId!).Distinct().ToList();
        return string.Join("|", ids.Select(id => SoundSocket.Audio.Windows.ProcessLoopbackStream.FindProcess(id) is null ? "0" : "1"));
    }

    private string DefaultSignature()
    {
        try
        {
            return (Backend.GetInputs().FirstOrDefault(d => d.IsDefault)?.Id ?? "")
                 + "#" + (Backend.GetOutputs().FirstOrDefault(d => d.IsDefault)?.Id ?? "");
        }
        catch { return _defaultSignature; }
    }

    private static bool UsesDefaultDevice(AppSettings s) =>
        (s.MonitorEnabled && BackendFactory.IsDefault(s.MonitorDeviceId))
        || s.Graph.Nodes.Any(n => n.Type is NodeTypes.Input or NodeTypes.Output or NodeTypes.Loopback && BackendFactory.IsDefault(n.DeviceId));

    private static bool SameHotkeys(List<HotkeyBinding> a, List<HotkeyBinding> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Keys == p.Second.Keys && p.First.Action == p.Second.Action && p.First.Target == p.Second.Target);

    public void Dispose()
    {
        _watchdog?.Dispose();
        Engine.Dispose();
        Hotkeys.Dispose();
        Backend.Dispose();
    }
}
