using SoundSocket.Audio;
using SoundSocket.Engine;
using SoundSocket.Platform;
using SoundSocket.Settings;
using SoundSocket.Update;

namespace SoundSocket.Api;

/// <summary>Holds the current settings and ties the engine, hotkeys and auto start together.</summary>
public sealed partial class AppState : IDisposable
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
    public MidiControl Midi { get; }
    private readonly Timer _saveLater;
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
        Hotkeys = HotkeyServiceFactory.Create(b => Notify(RunAction(b.Action, b.Target)), (b, down) => Notify(Hold(b.Action, b.Target, down)));
        _saveLater = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        Midi = new MidiControl(this);
        Url = $"http://127.0.0.1:{settings.Port}/";
    }

    public AppSettings Settings
    {
        get { lock (_lock) return SettingsStore.Clone(_settings); }
    }

    public void Start()
    {
        LoadWorkspace();
        StartRack();
        RelinkDevices(starting: true);
        lock (_lock)
        {
            VirtualDeviceProblems = Backend.EnsureVirtualDevices(_settings.VirtualDevices).ToList();
            Engine.Start(_settings);
            HotkeyProblems = Hotkeys.Apply(EffectiveHotkeys(_settings.Hotkeys)).ToList();
            AutoStart.Apply(_settings.AutoStart, _settings.StartInBackground);
            Midi.Configure(_settings.Midi);
            _deviceSignature = DeviceSignature();
            _defaultSignature = DefaultSignature();
            SoundStore.CleanUp(_settings.Graph.Nodes.Where(n => n.Clips != null).SelectMany(n => n.Clips!).Select(c => c.File));
        }
        // Every few seconds: if something failed to open and the device list changed
        // (e.g. headset plugged back in), restart so it comes back on its own.
        _watchdog = new Timer(_ => Watchdog(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <param name="persist">False for rapid changes (MIDI knobs): saved to disk a moment later instead of every time.</param>
    public void Update(AppSettings incoming, bool persist = true)
    {
        incoming = SettingsStore.Normalize(incoming);
        lock (_lock)
        {
            var old = _settings;
            incoming.Port = old.Port; // port changes need a restart; set it in the file
            _settings = incoming;
            Revision++;
            if (persist) SaveNow();
            else try { _saveLater.Change(1000, Timeout.Infinite); } catch (ObjectDisposedException) { SaveNow(); } // shutting down: save straight away

            if (!old.VirtualDevices.SequenceEqual(incoming.VirtualDevices))
            {
                foreach (var removed in old.VirtualDevices.Except(incoming.VirtualDevices))
                    try { Backend.RemoveVirtualDevice(removed); } catch (Exception e) { Log.Warn(e.Message); }
                VirtualDeviceProblems = Backend.EnsureVirtualDevices(incoming.VirtualDevices).ToList();
            }

            Engine.Apply(incoming);

            // Rack blocks on the canvas change the keys too, so compare the rules as well.
            var oldRack = RackRules.FromGraph(old.Graph);
            var newRack = RackRules.FromGraph(incoming.Graph);
            bool rackSame = System.Text.Json.JsonSerializer.Serialize(oldRack) == System.Text.Json.JsonSerializer.Serialize(newRack);
            if (!rackSame) RackChanged();
            if (!SameHotkeys(old.Hotkeys, incoming.Hotkeys) || !rackSame)
                HotkeyProblems = Hotkeys.Apply(EffectiveHotkeys(incoming.Hotkeys)).ToList();

            if (old.AutoStart != incoming.AutoStart || old.StartInBackground != incoming.StartInBackground)
                AutoStart.Apply(incoming.AutoStart, incoming.StartInBackground);

            if (!SameMidi(old.Midi, incoming.Midi)) Midi.Configure(incoming.Midi);
        }
    }

    private void SaveNow()
    {
        lock (_lock)
        {
            try { _saveLater.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            try { _store.Save(_settings); }
            catch (Exception e) { Log.Error($"Couldn't save settings: {e.Message}"); } // keep going: the audio still updates
            SyncWorkspace();
        }
    }

    private static bool SameMidi(MidiConfig a, MidiConfig b) =>
        System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);

    /// <summary>MIDI knobs/faders: set several volumes at once (not saved to disk right away).</summary>
    public void ApplyKnobs(IEnumerable<(string Action, string? Target, int Value)> knobs)
    {
        var list = knobs.ToList();
        if (list.Count == 0) return;
        ApplyAction(null!, x =>
        {
            foreach (var (action, target, value) in list)
            {
                switch (action)
                {
                    case MidiActions.NodeVolume when NodeIn(x, target ?? "") is { } n:
                        n.GainDb = Math.Round(MidiControl.KnobToDb(value), 1);
                        break;
                    case MidiActions.LinkVolume when x.Graph.Links.FirstOrDefault(l => l.Id == target) is { } l:
                        l.GainDb = Math.Round(MidiControl.KnobToDb(value), 1);
                        break;
                    case MidiActions.FaderLevel when NodeIn(x, target ?? "") is { Type: NodeTypes.Fader } f:
                        f.Fx.Fader.Level = Math.Round(value / 127.0, 3);
                        if (f.Fx.Fader.Level > 0) f.Fx.Fader.LastLevel = f.Fx.Fader.Level;
                        break;
                }
            }
        }, persist: false);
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

    /// <summary>The keybind pop-up (Windows; does nothing elsewhere).</summary>
    public IKeyNotifier KeyNotifier { get; } = KeyNotifierFactory.Create();

    /// <summary>After a keybind or MIDI button: show what happened, if that's switched on in Settings.</summary>
    public string Notify(string message)
    {
        if (!string.IsNullOrWhiteSpace(message) && Settings.KeybindNotifications)
        {
            try { KeyNotifier.Show(message); } catch (Exception e) { Log.Warn($"Keybind pop-up: {e.Message}"); }
        }
        return message;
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

            case HotkeyActions.SaveReplay:
            {
                if (!string.IsNullOrEmpty(target) && !Settings.Graph.Nodes.Any(n => n.Id == target && n.Type == NodeTypes.Replay))
                    return "That Instant replay node doesn't exist anymore.";
                if (!Engine.HasReplay) return "Add an Instant replay node and wire something into it first.";
                var saved = Engine.SaveReplays(target);
                if (saved.Count == 0) return "Nothing to save yet: the replay is still empty.";
                var first = saved[0];
                return saved.Count == 1
                    ? $"💾 Saved the last {Math.Round(first.Seconds)} s: {Path.GetFileName(first.Path)}"
                    : $"💾 Saved {saved.Count} replays.";
            }

            case HotkeyActions.PlayReplay:
            case HotkeyActions.StopReplay:
            {
                var rpNode = Settings.Graph.Nodes.FirstOrDefault(n => n.Id == target && n.Type == NodeTypes.Replay);
                if (rpNode == null) return "Pick an Instant replay node.";
                if (action == HotkeyActions.StopReplay) { Engine.StopReplay(rpNode.Id); return "■ Replay stopped."; }
                return Engine.PlayReplay(rpNode.Id, null);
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
                bool v = !st.MuteAll;
                ApplyAction(st, x => x.MuteAll = v);
                return v ? "Everything muted." : "Unmuted.";
            }

            case HotkeyActions.PushToTalk:
            case HotkeyActions.PushToMute:
                return Hold(action, target, true); // a plain press (e.g. from a button) = pressed

            case HotkeyActions.ToggleMute:
            case HotkeyActions.ToggleMonitor:
            case HotkeyActions.ToggleLink:
            case HotkeyActions.ToggleBypass:
            case HotkeyActions.ToggleSwitch:
            case HotkeyActions.FaderUp:
            case HotkeyActions.FaderDown:
                var s = Settings;
                if (action == HotkeyActions.ToggleLink)
                {
                    var link = s.Graph.Links.FirstOrDefault(l => l.Id == target);
                    if (link == null) return "That wire doesn't exist anymore.";
                    bool lm = !link.Muted;
                    var linkId = link.Id;
                    ApplyAction(s, x => { if (x.Graph.Links.FirstOrDefault(l => l.Id == linkId) is { } l) l.Muted = lm; });
                    return lm ? "Wire muted." : "Wire unmuted.";
                }
                var node = s.Graph.Nodes.FirstOrDefault(n => n.Id == target);
                if (node == null) return "That node doesn't exist anymore.";
                if (action == HotkeyActions.ToggleSwitch && node.Type == NodeTypes.Switch)
                {
                    bool on = !node.Fx.Switch.On;
                    var nid = node.Id;
                    ApplyAction(s, x => { if (NodeIn(x, nid) is { } nn) nn.Fx.Switch.On = on; });
                    if (node.Fx.Switch.Mode == SwitchModes.FlipFlop) return $"{node.Name}: → Out {(on ? 1 : 2)}";
                    return $"{node.Name}: {(on ? "on (audio passes)" : "off (silent)")}";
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
                    double lvl = f.Level, last = f.LastLevel;
                    var fid = node.Id;
                    ApplyAction(s, x => { if (NodeIn(x, fid) is { } nn) { nn.Fx.Fader.Level = lvl; nn.Fx.Fader.LastLevel = last; } });
                    return $"{node.Name}: {Math.Round(lvl * 100)}%";
                }
                if (action is HotkeyActions.ToggleSwitch or HotkeyActions.FaderUp or HotkeyActions.FaderDown)
                    return "That hotkey needs a Switch or Slider pedal.";
                if (action == HotkeyActions.ToggleBypass)
                {
                    if (!NodeTypes.IsEffect(node.Type)) return "That isn't a pedal.";
                    if (node.Type is NodeTypes.Switch or NodeTypes.Fader) return $"{node.Name} can't be bypassed: use its own on/off instead.";
                    bool bp = !node.Bypass;
                    var bid = node.Id;
                    ApplyAction(s, x => { if (NodeIn(x, bid) is { } nn) nn.Bypass = bp; });
                    return $"{node.Name}: {(bp ? "bypassed" : "on")}";
                }
                bool isMute = action == HotkeyActions.ToggleMute;
                bool val = isMute ? !node.Muted : !node.Monitor;
                var mid = node.Id;
                ApplyAction(s, x => { if (NodeIn(x, mid) is { } nn) { if (isMute) nn.Muted = val; else nn.Monitor = val; } });
                return isMute
                    ? $"{node.Name}: {(val ? "muted" : "unmuted")}"
                    : $"{node.Name}: monitor {(val ? "on" : "off")}";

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
        var id = node.Id;
        ApplyAction(s, x => { if (NodeIn(x, id) is { } nn) nn.Fx.Switch.On = on; });
        return $"{node.Name}: {(on ? "on" : "off")}";
    }

    private static NodeConfig? NodeIn(AppSettings s, string id) => s.Graph.Nodes.FirstOrDefault(n => n.Id == id);

    /// <summary>
    /// Hotkeys and buttons change settings on the server, while the window may still be holding an
    /// older copy that it's about to save. Each action is remembered (as "set X to this value") so a
    /// save from the window that hadn't seen it yet gets the action put back on top, instead of
    /// quietly undoing it (e.g. cutting off push-to-talk while you move a knob).
    /// </summary>
    private readonly List<(int Revision, Action<AppSettings> Redo)> _actionLog = [];

    private void ApplyAction(AppSettings _, Action<AppSettings> change, bool persist = true)
    {
        lock (_lock)
        {
            // Apply to the latest settings (not the copy the action looked at), so nothing else is lost.
            var s = SettingsStore.Clone(_settings);
            change(s);
            Update(s, persist);
            _actionLog.Add((Revision, change));
            if (_actionLog.Count > 200) _actionLog.RemoveRange(0, _actionLog.Count - 200);
        }
    }

    /// <summary>A save from the window. Returns true if actions it hadn't seen were put back on top.</summary>
    public bool UpdateFromWindow(AppSettings incoming, int? baseRevision)
    {
        lock (_lock)
        {
            bool rebased = false;
            if (baseRevision is int b && b < Revision)
                foreach (var (rev, redo) in _actionLog)
                    if (rev > b) { try { redo(incoming); rebased = true; } catch (Exception e) { Log.Warn($"Re-applying an action: {e.Message}"); } }
            Update(incoming);
            return rebased;
        }
    }

    private void Watchdog()
    {
        // A MIDI controller plugged in (or out) since: connect to it.
        try { MidiConfig m; lock (_lock) m = _settings.Midi; if (m.Enabled) Midi.Configure(m); } catch { }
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
            if (RelinkDevices()) return; // found a missing device under a new id: Update restarted the engine
            var sig = DeviceSignature();
            if (sig != _deviceSignature)
            {
                Log.Info("Device list changed. Restarting engine.");
                RestartEngine();
            }
        }
        catch (Exception e) { Log.Warn($"Watchdog: {e.Message}"); }
    }

    /// <summary>
    /// Windows gives a device a new id when it's plugged into another USB port, after driver updates,
    /// or on another PC. Nodes remember the device's name too: if the saved id isn't there any more
    /// but a device with the same name is, switch to it. Also notes the name for nodes that don't
    /// have one yet (setups from before names were saved), so this works next time.
    /// Returns true if it changed anything.
    /// </summary>
    public bool RelinkDevices(bool starting = false)
    {
        IReadOnlyList<DeviceInfo> inputs, outputs, loopbacks;
        try { inputs = Backend.GetInputs(); outputs = Backend.GetOutputs(); loopbacks = Backend.GetLoopbacks(); }
        catch { return false; }
        var s = Settings;
        if (!RelinkByName(s, inputs, outputs, loopbacks)) return false;
        if (starting)
        {
            // The engine isn't running yet: just take the fixed settings; it starts with them.
            lock (_lock) { _settings = SettingsStore.Normalize(s); Revision++; }
            try { _saveLater.Change(1000, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }
        else Update(s);
        return true;
    }

    /// <summary>The matching for RelinkDevices (no devices or engine needed, so it can be tested).</summary>
    public static bool RelinkByName(AppSettings s, IReadOnlyList<DeviceInfo> inputs, IReadOnlyList<DeviceInfo> outputs, IReadOnlyList<DeviceInfo> loopbacks)
    {
        bool changed = false;
        foreach (var n in s.Graph.Nodes)
        {
            var list = n.Type switch
            {
                NodeTypes.Input => inputs,
                NodeTypes.Output => outputs,
                NodeTypes.Loopback => loopbacks,
                _ => null,
            };
            if (list == null || string.IsNullOrEmpty(n.DeviceId)) continue;
            var here = list.FirstOrDefault(d => d.Id == n.DeviceId);
            if (here != null)
            {
                if (string.IsNullOrEmpty(n.DeviceName)) { n.DeviceName = here.Name; changed = true; }
                continue;
            }
            if (string.IsNullOrEmpty(n.DeviceName)) continue;
            var byName = list.Where(d => string.Equals(d.Name, n.DeviceName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count != 1) continue; // none, or several with that name: can't tell which
            Log.Info($"\"{n.DeviceName}\" has a new id now; {n.Name} follows it.");
            n.DeviceId = byName[0].Id;
            changed = true;
        }
        return changed;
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
        _rackTimer?.Dispose();
        Midi.Dispose();
        SaveNow(); // anything a MIDI knob changed in the last second
        _saveLater.Dispose(); // no late save firing while we shut down
        Engine.Dispose();
        Hotkeys.Dispose();
        KeyNotifier.Dispose();
        Backend.Dispose();
    }
}
