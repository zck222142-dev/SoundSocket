using System.Collections.Concurrent;
using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Api;

/// <summary>
/// Connects a MIDI controller to SoundSocket. Knobs/faders (CC) set volumes; pads, keys and
/// buttons run hotkey actions (push-to-talk/mute follow the button being held).
/// Knob moves arrive many times a second, so they're applied about 25 times a second.
/// </summary>
public sealed class MidiControl : IDisposable
{
    private readonly AppState _state;
    private readonly object _lock = new();
    private IDisposable? _input;
    private string? _openName;
    private MidiConfig _cfg = new();
    private readonly ConcurrentDictionary<string, int> _knobs = new();     // mapping id → latest value 0..127
    private readonly ConcurrentDictionary<string, bool> _pressed = new();  // CC buttons: is it down
    private readonly Timer _apply;

    public string Status { get; private set; } = "Off";

    /// <summary>The last message received (for "Learn").</summary>
    public (int Seq, string Kind, int Channel, int Number, int Value) Last { get; private set; } = (0, "", 0, 0, 0);

    public MidiControl(AppState state)
    {
        _state = state;
        _apply = new Timer(_ => ApplyKnobs(), null, 40, 40);
    }

    /// <summary>Called when settings change and every few seconds (to pick up a controller plugged in later).</summary>
    public void Configure(MidiConfig cfg)
    {
        lock (_lock)
        {
            _cfg = cfg;
            if (!cfg.Enabled)
            {
                Close();
                Status = "Off";
                return;
            }
            bool wantsOther = _input != null && !string.IsNullOrEmpty(cfg.Device) && !string.Equals(cfg.Device, _openName, StringComparison.OrdinalIgnoreCase);
            if (wantsOther) Close();
            if (_input != null)
            {
                // Still plugged in?
                if (MidiInputs.List().Contains(_openName!, StringComparer.OrdinalIgnoreCase)) return;
                Close();
            }
            try
            {
                _input = MidiInputs.Open(cfg.Device, OnMessage, out var name);
                _openName = name;
                Status = _input != null ? $"Connected: {name}" : string.IsNullOrEmpty(cfg.Device) ? "No MIDI controller found. Plug one in." : $"\"{cfg.Device}\" isn't plugged in.";
                if (_input != null) Log.Info($"MIDI controller connected: {name}");
            }
            catch (Exception e)
            {
                _input = null;
                Status = $"Couldn't open the controller: {e.Message}";
                Log.Warn(Status);
            }
        }
    }

    private void Close()
    {
        try { _input?.Dispose(); } catch { }
        _input = null;
        _openName = null;
    }

    private void OnMessage(int status, int d1, int d2)
    {
        int type = status & 0xF0, ch = status & 0x0F;
        string kind;
        bool down;
        if (type == 0xB0) { kind = MidiKinds.Cc; down = d2 >= 64; }
        else if (type == 0x90) { kind = MidiKinds.Note; down = d2 > 0; }       // note on (velocity 0 = off)
        else if (type == 0x80) { kind = MidiKinds.Note; down = false; }       // note off
        else return;
        if (kind == MidiKinds.Cc || down) Last = (Last.Seq + 1, kind, ch, d1, d2);

        MidiConfig cfg;
        lock (_lock) cfg = _cfg;
        foreach (var m in cfg.Mappings)
        {
            if (m.Kind != kind || m.Number != d1 || (m.Channel >= 0 && m.Channel != ch) || string.IsNullOrEmpty(m.Action)) continue;
            if (MidiActions.IsContinuous(m.Action))
            {
                if (kind == MidiKinds.Cc) _knobs[m.Id] = d2;
                continue;
            }
            // A button. For CC buttons, only react when it changes between up and down.
            if (kind == MidiKinds.Cc)
            {
                bool was = _pressed.TryGetValue(m.Id, out var p) && p;
                if (was == down) continue;
                _pressed[m.Id] = down;
            }
            Press(m, down);
        }
    }

    private void Press(MidiMapping m, bool down)
    {
        try
        {
            if (m.Action is HotkeyActions.PushToTalk or HotkeyActions.PushToMute) _state.Notify(_state.Hold(m.Action, m.Target, down));
            else if (down) _state.Notify(_state.RunAction(m.Action, m.Target));
        }
        catch (Exception e) { Log.Warn($"MIDI action: {e.Message}"); }
    }

    private void ApplyKnobs()
    {
        if (_knobs.IsEmpty) return;
        var values = new Dictionary<string, int>();
        foreach (var id in _knobs.Keys.ToList())
            if (_knobs.TryRemove(id, out var v)) values[id] = v;
        if (values.Count == 0) return;
        MidiConfig cfg;
        lock (_lock) cfg = _cfg;
        var maps = cfg.Mappings.Where(m => values.ContainsKey(m.Id)).Select(m => (m.Action, m.Target, Value: values[m.Id])).ToList();
        try { _state.ApplyKnobs(maps); }
        catch (Exception e) { Log.Warn($"MIDI knob: {e.Message}"); }
    }

    /// <summary>0..127 → dB: the top is 0 dB (unchanged), the bottom is silent; feels like a mixer fader.</summary>
    public static double KnobToDb(int value)
    {
        double v = Math.Clamp(value, 0, 127) / 127.0;
        return v <= 0 ? -60 : Math.Max(-60, 40 * Math.Log10(v));
    }

    public void Dispose()
    {
        _apply.Dispose();
        lock (_lock) Close();
    }
}
