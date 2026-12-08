using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SoundSocket.Platform;

/// <summary>
/// The SoundSocket icon next to the clock (Windows). Double-click opens the window; right-click
/// shows a menu: Open, Mute all, Restart engine, Quit. Uses Windows' own tray functions directly.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrayIcon : IDisposable
{
    public sealed record Actions(Action Open, Action ToggleMuteAll, Func<bool> IsMuted, Action RestartEngine, Action Quit);

    private const int WM_APP_TRAY = 0x8000 + 1;
    private const int WM_CLOSE = 0x0010, WM_DESTROY = 0x0002, WM_NULL = 0x0000, WM_COMMAND = 0x0111;
    private const int WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const int CMD_OPEN = 1, CMD_MUTE = 2, CMD_RESTART = 3, CMD_QUIT = 4;

    private readonly Actions _actions;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private WndProc? _wndProc; // kept so it isn't garbage-collected
    private IntPtr _hwnd, _icon;
    private uint _taskbarCreated;

    public TrayIcon(Actions actions)
    {
        _actions = actions;
        _thread = new Thread(Run) { IsBackground = true, Name = "SoundSocket tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(3000);
    }

    private void Run()
    {
        try
        {
            var hInstance = GetModuleHandleW(null);
            _wndProc = Proc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = "SoundSocketTray",
            };
            RegisterClassExW(ref wc);
            _hwnd = CreateWindowExW(0, "SoundSocketTray", "SoundSocket", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated"); // Explorer restarted: add the icon again

            var exe = Environment.ProcessPath ?? "";
            if (ExtractIconExW(exe, 0, IntPtr.Zero, out _icon, 1) == 0 || _icon == IntPtr.Zero)
                _icon = LoadIconW(IntPtr.Zero, (IntPtr)32512); // standard app icon
            AddIcon();
        }
        catch (Exception e)
        {
            Log.Warn($"Tray icon: {e.Message}");
        }
        finally { _ready.Set(); }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private void AddIcon()
    {
        var data = NewData();
        Shell_NotifyIconW(NIM_ADD, ref data);
    }

    private NOTIFYICONDATA NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_APP_TRAY,
        hIcon = _icon,
        szTip = "SoundSocket",
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_APP_TRAY)
        {
            int ev = (int)lParam & 0xFFFF;
            if (ev == WM_LBUTTONDBLCLK) Safe(_actions.Open);
            else if (ev is WM_RBUTTONUP or WM_CONTEXTMENU) ShowMenu();
            return IntPtr.Zero;
        }
        if (msg == _taskbarCreated && _taskbarCreated != 0) { AddIcon(); return IntPtr.Zero; }
        if (msg == WM_CLOSE) { DestroyWindow(hwnd); return IntPtr.Zero; }
        if (msg == WM_DESTROY) { PostQuitMessage(0); return IntPtr.Zero; }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenuW(menu, 0, (UIntPtr)CMD_OPEN, "Open SoundSocket");
        bool muted = false;
        try { muted = _actions.IsMuted(); } catch { }
        AppendMenuW(menu, muted ? 0x8u /* MF_CHECKED */ : 0u, (UIntPtr)CMD_MUTE, "Mute all");
        AppendMenuW(menu, 0, (UIntPtr)CMD_RESTART, "Restart audio engine");
        AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, UIntPtr.Zero, null);
        AppendMenuW(menu, 0, (UIntPtr)CMD_QUIT, "Quit SoundSocket");
        GetCursorPos(out var pt);
        SetForegroundWindow(_hwnd); // so the menu closes when you click elsewhere
        int cmd = TrackPopupMenu(menu, 0x0100 /* TPM_RETURNCMD */ | 0x0002 /* TPM_RIGHTBUTTON */, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        switch (cmd)
        {
            case CMD_OPEN: Safe(_actions.Open); break;
            case CMD_MUTE: Safe(_actions.ToggleMuteAll); break;
            case CMD_RESTART: Safe(_actions.RestartEngine); break;
            case CMD_QUIT: Safe(_actions.Quit); break;
        }
    }

    private static void Safe(Action a)
    {
        ThreadPool.QueueUserWorkItem(_ => { try { a(); } catch (Exception e) { Log.Warn($"Tray: {e.Message}"); } });
    }

    public void Dispose()
    {
        try
        {
            var data = NewData();
            Shell_NotifyIconW(NIM_DELETE, ref data);
            PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    // ---- Windows functions (user32 / shell32) ----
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr LoadIconW(IntPtr inst, IntPtr name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, IntPtr large, out IntPtr small, uint count);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(int msg, ref NOTIFYICONDATA data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}
