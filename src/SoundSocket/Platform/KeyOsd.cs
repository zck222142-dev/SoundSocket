using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SoundSocket.Platform;

/// <summary>Shows a short "this happened" message after a keybind, even while SoundSocket is in the background.</summary>
public interface IKeyNotifier : IDisposable
{
    void Show(string text);
}

public static class KeyNotifierFactory
{
    public static IKeyNotifier Create() => OperatingSystem.IsWindows() ? new KeyOsd() : new NoKeyNotifier();
}

public sealed class NoKeyNotifier : IKeyNotifier
{
    public void Show(string text) { }
    public void Dispose() { }
}

/// <summary>
/// A small dark pill near the bottom of the screen, like Windows' own volume pop-up: shows for about
/// 1.5 seconds, then fades out. It sits on top of games and other windows but never takes the focus
/// and lets clicks go through. Drawn with Windows' own functions (user32 / gdi32).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class KeyOsd : IKeyNotifier
{
    private const uint WM_APP_SHOW = 0x8000 + 2, WM_PAINT = 0x000F, WM_TIMER = 0x0113, WM_CLOSE = 0x0010, WM_DESTROY = 0x0002;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    private const int SW_HIDE = 0, LWA_ALPHA = 2;
    private const uint DT_CENTER = 0x1, DT_VCENTER = 0x4, DT_SINGLELINE = 0x20, DT_CALCRECT = 0x400, DT_NOPREFIX = 0x800;
    private const int TIMER_HOLD = 1, TIMER_FADE = 2, HOLD_MS = 1500, FADE_MS = 30;
    private const byte FULL = 235;
    private const int PAD_X = 26, PAD_Y = 14, ACCENT_W = 5, FROM_BOTTOM = 70;

    private readonly object _gate = new();
    private Thread? _thread;
    private readonly ManualResetEventSlim _ready = new();
    private WndProc? _wndProc; // kept so it isn't garbage-collected
    private IntPtr _hwnd, _font, _bg, _accent;
    private string _text = "";
    private int _alpha;
    private double _scale = 1; // screen scaling (1.5 at 150%), so the pop-up is sharp and the right size

    public void Show(string text)
    {
        // Emoji don't draw in Windows' classic text functions: leave them out.
        text = new string(text.Where(c => !char.IsSurrogate(c) && c != '️').ToArray()).Trim();
        if (text.Length == 0) return;
        if (text.Length > 80) text = text[..77] + "...";
        lock (_gate)
        {
            _text = text;
            if (_thread == null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "SoundSocket keybind pop-up" };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                _ready.Wait(3000);
            }
        }
        if (_hwnd != IntPtr.Zero) PostMessageW(_hwnd, (int)WM_APP_SHOW, IntPtr.Zero, IntPtr.Zero);
    }

    private void Run()
    {
        try
        {
            // Sharp text on scaled screens: this thread's window works in real pixels.
            try { SetThreadDpiAwarenessContext(new IntPtr(-4) /* PER_MONITOR_AWARE_V2 */); } catch { /* older Windows 10 */ }
            var hInstance = GetModuleHandleW(null);
            _wndProc = Proc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = "SoundSocketKeyOsd",
            };
            RegisterClassExW(ref wc);
            _hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE,
                "SoundSocketKeyOsd", "SoundSocket", WS_POPUP, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            try { _scale = Math.Max(1, GetDpiForWindow(_hwnd) / 96.0); } catch { /* older Windows 10 */ }
            _font = CreateFontW(-S(20), 0, 0, 0, 600, 0, 0, 0, 1 /* DEFAULT_CHARSET */, 0, 0, 5 /* CLEARTYPE_QUALITY */, 0, "Segoe UI");
            _bg = CreateSolidBrush(Rgb(0x1e, 0x23, 0x2b));
            _accent = CreateSolidBrush(Rgb(0x3d, 0xd6, 0x8c));
        }
        catch (Exception e)
        {
            Log.Warn($"Keybind pop-up: {e.Message}");
        }
        finally { _ready.Set(); }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private int S(int px) => (int)Math.Round(px * _scale);

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_APP_SHOW:
                Place(hwnd);
                return IntPtr.Zero;
            case WM_TIMER when (int)wParam == TIMER_HOLD:
                KillTimer(hwnd, (UIntPtr)TIMER_HOLD);
                SetTimer(hwnd, (UIntPtr)TIMER_FADE, FADE_MS, IntPtr.Zero);
                return IntPtr.Zero;
            case WM_TIMER when (int)wParam == TIMER_FADE:
                _alpha -= 25;
                if (_alpha <= 0)
                {
                    KillTimer(hwnd, (UIntPtr)TIMER_FADE);
                    ShowWindow(hwnd, SW_HIDE);
                }
                else SetLayeredWindowAttributes(hwnd, 0, (byte)_alpha, LWA_ALPHA);
                return IntPtr.Zero;
            case WM_PAINT:
                Paint(hwnd);
                return IntPtr.Zero;
            case WM_CLOSE:
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>Sizes the pill to the text, puts it bottom-centre of the main screen and shows it.</summary>
    private void Place(IntPtr hwnd)
    {
        string text;
        lock (_gate) text = _text;
        var r = new RECT();
        var dc = GetDC(hwnd);
        var old = SelectObject(dc, _font);
        DrawTextW(dc, text, -1, ref r, DT_CALCRECT | DT_SINGLELINE | DT_NOPREFIX);
        SelectObject(dc, old);
        ReleaseDC(hwnd, dc);

        int w = r.Right - r.Left + S(PAD_X) * 2 + S(ACCENT_W), h = r.Bottom - r.Top + S(PAD_Y) * 2;
        var work = new RECT();
        SystemParametersInfoW(0x30 /* SPI_GETWORKAREA */, 0, ref work, 0);
        int x = work.Left + (work.Right - work.Left - w) / 2, y = work.Bottom - h - S(FROM_BOTTOM);

        KillTimer(hwnd, (UIntPtr)TIMER_FADE);
        _alpha = FULL;
        SetLayeredWindowAttributes(hwnd, 0, FULL, LWA_ALPHA);
        SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        SetWindowRgn(hwnd, CreateRoundRectRgn(0, 0, w + 1, h + 1, h, h), true); // the window keeps the region
        InvalidateRect(hwnd, IntPtr.Zero, true);
        KillTimer(hwnd, (UIntPtr)TIMER_HOLD);
        SetTimer(hwnd, (UIntPtr)TIMER_HOLD, HOLD_MS, IntPtr.Zero);
    }

    private void Paint(IntPtr hwnd)
    {
        string text;
        lock (_gate) text = _text;
        var dc = BeginPaint(hwnd, out var ps);
        GetClientRect(hwnd, out var rc);
        FillRect(dc, ref rc, _bg);
        var bar = new RECT { Left = rc.Left + S(PAD_X) / 2, Top = rc.Top + S(PAD_Y), Right = rc.Left + S(PAD_X) / 2 + S(ACCENT_W), Bottom = rc.Bottom - S(PAD_Y) };
        FillRect(dc, ref bar, _accent);
        var textRect = new RECT { Left = rc.Left + S(ACCENT_W), Top = rc.Top, Right = rc.Right, Bottom = rc.Bottom };
        var old = SelectObject(dc, _font);
        SetBkMode(dc, 1 /* TRANSPARENT */);
        SetTextColor(dc, Rgb(0xee, 0xf1, 0xf5));
        DrawTextW(dc, text, -1, ref textRect, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
        SelectObject(dc, old);
        EndPaint(hwnd, ref ps);
    }

    public void Dispose()
    {
        try { if (_hwnd != IntPtr.Zero) PostMessageW(_hwnd, (int)WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
    }

    // ---- Windows functions (user32 / gdi32) ----
    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr rgn, bool redraw);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, int flags);
    [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref RECT rect, IntPtr brush);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawTextW(IntPtr dc, string text, int count, ref RECT rect, uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SystemParametersInfoW(uint action, uint param, ref RECT rect, uint winIni);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike, uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}
