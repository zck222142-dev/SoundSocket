#if WINDOWS_SHELL
// Windows Forms adds its own Timer to every file. Name the one the app means, everywhere on Windows.
global using Timer = System.Threading.Timer;

using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SoundSocket.Platform;

/// <summary>
/// The SoundSocket window: a real app window (own icon, pins to the taskbar, Alt+Tab) that shows the
/// same web page the engine serves. The window only shows the UI; the engine runs in the background.
/// Uses Microsoft's WebView2 (the Edge engine). If WebView2 isn't available, it falls back to the browser.
/// </summary>
public static class WebShell
{
    private const string AppId = "Referee_Kenobi.SoundSocket";
    private static readonly object Lock = new();
    private static System.Windows.Forms.Form? _form;
    private static Thread? _owner;

    [DllImport("shell32.dll")]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static bool Available => true;

    /// <summary>Open the window in the running app (first call) or bring it back (after it was closed to the tray).</summary>
    public static void OpenWindow(string url)
    {
        lock (Lock)
        {
            if (_owner != null && _owner.IsAlive)
            {
                var form = _form;
                form?.BeginInvoke(() =>
                {
                    if (form.IsDisposed) return;
                    form.Show();
                    if (form.WindowState == System.Windows.Forms.FormWindowState.Minimized)
                        form.WindowState = System.Windows.Forms.FormWindowState.Normal;
                    form.Activate();
                });
                return;
            }
            // Keeps the window alive: closing it hides it, and the engine keeps running in the tray.
            _owner = StartThread(url, keepAlive: true);
        }
    }

    /// <summary>Second copy launched while SoundSocket is already running: show a window until it's closed.</summary>
    public static void RunViewer(string url)
    {
        var thread = StartThread(url, keepAlive: false);
        thread.Join();
    }

    /// <summary>Close the window when SoundSocket is quitting.</summary>
    public static void Close()
    {
        var form = _form;
        if (form == null || form.IsDisposed) return;
        try { form.BeginInvoke(() => { if (!form.IsDisposed) form.Close(); }); } catch { }
    }

    private static Thread StartThread(string url, bool keepAlive)
    {
        var thread = new Thread(() => Run(url, keepAlive))
        {
            // Background: the window never keeps SoundSocket alive. Quitting ends it.
            IsBackground = true,
            Name = "SoundSocket window",
        };
        thread.SetApartmentState(ApartmentState.STA); // WebView2 and Windows Forms need an STA thread.
        thread.Start();
        return thread;
    }

    private static void Run(string url, bool keepAlive)
    {
        try { SetCurrentProcessExplicitAppUserModelID(AppId); }
        catch (Exception e) { Log.Warn($"Couldn't set the taskbar app id: {e.Message}"); }

        System.Windows.Forms.Application.EnableVisualStyles();

        var form = new System.Windows.Forms.Form
        {
            Text = "SoundSocket",
            Width = 1280,
            Height = 800,
            MinimumSize = new System.Drawing.Size(640, 480),
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
        };
        try { form.Icon = System.Drawing.Icon.ExtractAssociatedIcon(AppPaths.ExePath); }
        catch { /* keep the default icon */ }

        var web = new WebView2
        {
            Dock = System.Windows.Forms.DockStyle.Fill,
            // Keep the browser's data (cache, sign-in) out of the install folder, which may be read-only.
            CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(AppPaths.ConfigDir, "WebView2"),
            },
        };
        form.Controls.Add(web);

        form.FormClosing += (_, e) =>
        {
            // The X button hides the window in owner mode, so the engine and tray keep running.
            if (keepAlive && e.CloseReason == System.Windows.Forms.CloseReason.UserClosing)
            {
                e.Cancel = true;
                form.Hide();
            }
        };

        form.Load += async (_, _) =>
        {
            try
            {
                await web.EnsureCoreWebView2Async();
                web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                web.Source = new Uri(url);
            }
            catch (Exception e)
            {
                // Usually means the WebView2 runtime isn't installed. Fall back to the browser.
                Log.Error($"Couldn't open the SoundSocket window ({e.Message}). Opening the browser instead.");
                form.Close();
                BrowserLauncher.Open(url);
            }
        };

        lock (Lock) _form = form;
        System.Windows.Forms.Application.Run(form);
        lock (Lock) _form = null;
    }
}
#else
namespace SoundSocket.Platform;

/// <summary>Linux (and any build without the Windows window): SoundSocket opens in the browser.</summary>
public static class WebShell
{
    public static bool Available => false;

    public static void OpenWindow(string url) => BrowserLauncher.Open(url);

    public static void RunViewer(string url) => BrowserLauncher.Open(url);

    public static void Close() { }
}
#endif
