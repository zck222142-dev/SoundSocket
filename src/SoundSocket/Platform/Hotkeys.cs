using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SoundSocket.Settings;

namespace SoundSocket.Platform;

/// <summary>A parsed key combo like Ctrl+Alt+R.</summary>
public readonly record struct KeyCombo(bool Ctrl, bool Alt, bool Shift, bool Win, uint VirtualKey)
{
    private static readonly Dictionary<string, uint> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20, ["PageUp"] = 0x21, ["PageDown"] = 0x22, ["End"] = 0x23, ["Home"] = 0x24,
        ["Left"] = 0x25, ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28,
        ["Insert"] = 0x2D, ["Delete"] = 0x2E, ["Pause"] = 0x13, ["ScrollLock"] = 0x91,
        ["Minus"] = 0xBD, ["Equal"] = 0xBB, ["Comma"] = 0xBC, ["Period"] = 0xBE, ["Slash"] = 0xBF,
        ["Semicolon"] = 0xBA, ["Quote"] = 0xDE, ["BracketLeft"] = 0xDB, ["BracketRight"] = 0xDD, ["Backslash"] = 0xDC,
        ["Backquote"] = 0xC0,
        ["CapsLock"] = 0x14, ["Tab"] = 0x09, ["Enter"] = 0x0D, ["Backspace"] = 0x08,
        ["NumAdd"] = 0x6B, ["NumSubtract"] = 0x6D, ["NumMultiply"] = 0x6A, ["NumDivide"] = 0x6F, ["NumDecimal"] = 0x6E,
        ["VolumeMute"] = 0xAD, ["VolumeDown"] = 0xAE, ["VolumeUp"] = 0xAF,
        ["MediaNext"] = 0xB0, ["MediaPrev"] = 0xB1, ["MediaStop"] = 0xB2, ["MediaPlayPause"] = 0xB3,
    };

    /// <summary>Parses "Ctrl+Alt+R". Returns null if it isn't a valid combo.</summary>
    public static KeyCombo? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        bool ctrl = false, alt = false, shift = false, win = false;
        uint vk = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = raw;
            switch (p.ToLowerInvariant())
            {
                case "ctrl" or "control": ctrl = true; continue;
                case "alt": alt = true; continue;
                case "shift": shift = true; continue;
                case "win" or "meta" or "super": win = true; continue;
            }
            if (vk != 0) return null; // two normal keys
            if (p.Length == 1 && char.IsAsciiLetterOrDigit(p[0])) vk = char.ToUpperInvariant(p[0]);
            else if ((p[0] is 'F' or 'f') && int.TryParse(p[1..], out int f) && f is >= 1 and <= 24) vk = (uint)(0x70 + f - 1);
            else if (p.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && p.Length == 4 && int.TryParse(p[3..], out int n) && n is >= 0 and <= 9) vk = (uint)(0x60 + n);
            else if (Named.TryGetValue(p, out var named)) vk = named;
            else return null;
        }
        return vk == 0 ? null : new KeyCombo(ctrl, alt, shift, win, vk);
    }
}

public interface IHotkeyService : IDisposable
{
    /// <summary>True if hotkeys work even when SoundSocket isn't focused.</summary>
    bool IsGlobal { get; }

    /// <summary>Registers the bindings. Returns the ones that failed (e.g. taken by another app).</summary>
    IReadOnlyList<string> Apply(IReadOnlyList<HotkeyBinding> bindings);
}

public static class HotkeyServiceFactory
{
    /// <param name="onPressed">A normal hotkey was pressed.</param>
    /// <param name="onHold">A hold hotkey (push-to-talk / push-to-mute) went down (true) or up (false).</param>
    public static IHotkeyService Create(Action<HotkeyBinding> onPressed, Action<HotkeyBinding, bool> onHold) =>
        OperatingSystem.IsWindows() ? new WindowsHotkeys(onPressed, onHold) : new NoGlobalHotkeys();

    public static bool IsHold(HotkeyBinding b) => b.Action is HotkeyActions.PushToTalk or HotkeyActions.PushToMute;
}

/// <summary>
/// Linux: there's no safe way to grab keys system-wide (especially on Wayland). Hotkeys still work
/// inside the SoundSocket window, and you can bind "SoundSocket --action record" in your desktop's
/// keyboard settings.
/// </summary>
public sealed class NoGlobalHotkeys : IHotkeyService
{
    public bool IsGlobal => false;
    public IReadOnlyList<string> Apply(IReadOnlyList<HotkeyBinding> bindings) => [];
    public void Dispose() { }
}

/// <summary>System-wide hotkeys on Windows, using RegisterHotKey on a dedicated thread.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsHotkeys : IHotkeyService
{
    private const uint WM_HOTKEY = 0x0312, WM_QUIT = 0x0012, WM_APP_RELOAD = 0x8001;
    private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    private readonly Action<HotkeyBinding> _onPressed;
    private readonly Action<HotkeyBinding, bool> _onHold;
    private readonly Thread _thread;
    // Hold hotkeys (push-to-talk) use a low-level keyboard hook, which also tells us when a key is let go.
    private IntPtr _hook;
    private LowLevelKeyboardProc? _hookProc; // kept in a field so it isn't garbage-collected
    private List<(HotkeyBinding Binding, KeyCombo Combo)> _holds = [];
    private bool[] _held = [];
    private readonly ManualResetEventSlim _queueReady = new();
    private uint _threadId;
    private IReadOnlyList<HotkeyBinding> _pending = [];
    private IReadOnlyList<HotkeyBinding> _active = [];
    private List<string> _failures = [];
    private readonly AutoResetEvent _applied = new(false);

    public bool IsGlobal => true;

    public WindowsHotkeys(Action<HotkeyBinding> onPressed, Action<HotkeyBinding, bool> onHold)
    {
        _onPressed = onPressed;
        _onHold = onHold;
        _thread = new Thread(Run) { IsBackground = true, Name = "SoundSocket hotkeys" };
        _thread.Start();
        _queueReady.Wait(2000);
    }

    public IReadOnlyList<string> Apply(IReadOnlyList<HotkeyBinding> bindings)
    {
        Volatile.Write(ref _pending, bindings.ToList());
        if (!PostThreadMessage(_threadId, WM_APP_RELOAD, IntPtr.Zero, IntPtr.Zero)) return ["Hotkeys aren't available."];
        _applied.WaitOne(2000);
        return _failures;
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // creates this thread's message queue
        _queueReady.Set();

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_APP_RELOAD)
            {
                for (int i = 0; i < _active.Count; i++) UnregisterHotKey(IntPtr.Zero, i + 1);
                var list = Volatile.Read(ref _pending);
                var failures = new List<string>();
                var holds = new List<(HotkeyBinding, KeyCombo)>();
                for (int i = 0; i < list.Count; i++)
                {
                    var combo = KeyCombo.Parse(list[i].Keys);
                    if (combo is not { } c) { if (!string.IsNullOrWhiteSpace(list[i].Keys)) failures.Add($"{list[i].Keys}: not a valid key combo"); continue; }
                    if (HotkeyServiceFactory.IsHold(list[i])) { holds.Add((list[i], c)); continue; }
                    uint mods = MOD_NOREPEAT | (c.Ctrl ? MOD_CONTROL : 0) | (c.Alt ? MOD_ALT : 0) | (c.Shift ? MOD_SHIFT : 0) | (c.Win ? MOD_WIN : 0);
                    if (!RegisterHotKey(IntPtr.Zero, i + 1, mods, c.VirtualKey))
                        failures.Add($"{list[i].Keys}: already used by another app");
                }
                _active = list;
                _holds = holds;
                _held = new bool[holds.Count];
                if (holds.Count > 0 && _hook == IntPtr.Zero)
                {
                    _hookProc = HookProc;
                    _hook = SetWindowsHookExW(13 /* WH_KEYBOARD_LL */, _hookProc, GetModuleHandleW(null), 0);
                    if (_hook == IntPtr.Zero) failures.Add("Push-to-talk keys couldn't be set up.");
                }
                else if (holds.Count == 0 && _hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                }
                _failures = failures;
                _applied.Set();
            }
            else if (msg.message == WM_HOTKEY)
            {
                int idx = (int)msg.wParam - 1;
                if (idx >= 0 && idx < _active.Count)
                {
                    var b = _active[idx];
                    ThreadPool.QueueUserWorkItem(_ => { try { _onPressed(b); } catch (Exception e) { Log.Warn(e.Message); } });
                }
            }
        }
        for (int i = 0; i < _active.Count; i++) UnregisterHotKey(IntPtr.Zero, i + 1);
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    }

    /// <summary>Sees every key press and release. Must be quick; never blocks the key from the game.</summary>
    private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int msg = (int)wParam;
            uint vk = (uint)Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode
            bool down = msg is 0x100 or 0x104, up = msg is 0x101 or 0x105;
            var holds = _holds;
            var held = _held;
            for (int i = 0; i < holds.Count && i < held.Length; i++)
            {
                var c = holds[i].Combo;
                if (c.VirtualKey != vk) continue;
                if (down && !held[i] && ModifiersMatch(c))
                {
                    held[i] = true;
                    var b = holds[i].Binding;
                    ThreadPool.QueueUserWorkItem(_ => { try { _onHold(b, true); } catch (Exception e) { Log.Warn(e.Message); } });
                }
                else if (up && held[i])
                {
                    held[i] = false;
                    var b = holds[i].Binding;
                    ThreadPool.QueueUserWorkItem(_ => { try { _onHold(b, false); } catch (Exception e) { Log.Warn(e.Message); } });
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// <summary>
    /// The combo's modifiers must be held. Extra ones are fine: in a game you're often holding Shift
    /// (sprint) or Ctrl (crouch) when you press push-to-talk.
    /// </summary>
    private static bool ModifiersMatch(KeyCombo c)
    {
        static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        return (!c.Ctrl || Down(0x11)) && (!c.Alt || Down(0x12)) && (!c.Shift || Down(0x10)) && (!c.Win || Down(0x5B) || Down(0x5C));
    }

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc fn, IntPtr hMod, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);

    public void Dispose() => PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX, ptY;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
