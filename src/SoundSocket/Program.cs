using System.Net.Http.Json;
using SoundSocket.Api;
using SoundSocket.Audio;
using SoundSocket.Platform;
using SoundSocket.Settings;

// Command line:
//   SoundSocket                 open SoundSocket (or bring up the window if it's already running)
//   SoundSocket --background    start without opening the window (used by auto start)
//   SoundSocket --action record send an action to the running SoundSocket
//                               (record, restart, mute <id>, monitor <id>, link <id>) — handy for
//                               desktop keyboard shortcuts on Linux.

// Elevated helper mode (started by SoundSocket with an admin prompt): install/remove the mic plug-in.
if (args.Length >= 3 && args[0] == "--mic-plugin" && OperatingSystem.IsWindows())
    return SoundSocket.Audio.Windows.MicPluginInstaller.Run(args[1], args[2]);

// If anything ever crashes SoundSocket, write why to soundsocket.log (Settings → "Open log folder"),
// so a friend's "it just closed" can be tracked down.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    Log.Error($"CRASH: {(e.ExceptionObject as Exception)?.ToString() ?? e.ExceptionObject?.ToString()}");
TaskScheduler.UnobservedTaskException += (_, e) => { Log.Warn($"Background task failed: {e.Exception.GetBaseException()}"); e.SetObserved(); };

bool background = args.Contains("--background");
bool updated = args.Contains("--updated");
// The version the update was supposed to install (newer update scripts pass it).
int toIdx = Array.IndexOf(args, "--updated-to");
string? updatedTo = toIdx >= 0 && toIdx + 1 < args.Length ? args[toIdx + 1].TrimStart('v') : null;
int actionIdx = Array.IndexOf(args, "--action");

var store = new SettingsStore();
var settings = store.Load();
// Scenes: the first run copies the current setup into "Scene 1" (once). Nothing else changes yet.
// Existing installs (an older version, a scene folder, or a board already built) never see the first-run screen.
var existingInstall = Directory.Exists(SoundSocket.Settings.SceneStore.Dir) || !SoundSocket.Settings.SettingsStore.LooksFresh(settings.Graph);
try { SoundSocket.Settings.SceneStore.MigrateIfNeeded(settings); }
catch (Exception e) { Log.Warn($"Couldn't set up scenes: {e.Message}"); }
if (existingInstall && !settings.SetupDone) { settings.SetupDone = true; store.Save(settings); }
var url = $"http://127.0.0.1:{settings.Port}/";

using (var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(1) })
{
    probe.DefaultRequestHeaders.Add("X-SoundSocket", "1");

    if (actionIdx >= 0)
    {
        var action = args.ElementAtOrDefault(actionIdx + 1) ?? "";
        var target = args.ElementAtOrDefault(actionIdx + 2);
        try
        {
            var res = await probe.PostAsJsonAsync(url + "api/action", new { action, target });
            Console.WriteLine(await res.Content.ReadAsStringAsync());
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("SoundSocket isn't running.");
            return 1;
        }
    }

    // Only one SoundSocket at a time. If the same or a newer version is already running, just open
    // its window. If an OLDER one is still running (an update didn't close it), close it and take over.
    string? running = null;
    bool closedOld = false;
    try
    {
        var ping = await probe.GetAsync(url + "api/ping");
        if (ping.IsSuccessStatusCode)
        {
            try
            {
                var info = await ping.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                running = info.TryGetProperty("version", out var v) ? v.GetString() : null;
            }
            catch { }
            var theirs = SoundSocket.Update.Updater.ParseVersion(running);
            bool older = updated || theirs == null || theirs < SoundSocket.Update.Updater.CurrentVersion;
            if (!older)
            {
                // Already running: this copy just shows a window onto it, until that window is closed.
                if (!background) WebShell.RunViewer(url);
                return 0;
            }
            Log.Info($"An older SoundSocket ({running ?? "unknown version"}) is still running. Closing it.");
            closedOld = true;
            try { await probe.PostAsync(url + "api/quit", null); } catch { }
            for (int i = 0; i < 20; i++) // up to 10 seconds to close by itself
            {
                await Task.Delay(500);
                try { if (!(await probe.GetAsync(url + "api/ping")).IsSuccessStatusCode) break; }
                catch { break; }
            }
        }
    }
    catch { /* not running */ }

    // Right after an update, or when an old copy was found: make sure no old SoundSocket is left
    // (it could still hold the audio devices or the web page port).
    if (updated || closedOld) Instances.CloseOthers();
}

Log.Info($"SoundSocket {SoundSocket.Update.Updater.FullVersion} starting{(updated ? " (just updated)" : "")}.");
if (!string.IsNullOrEmpty(updatedTo) && !string.Equals(updatedTo, SoundSocket.Update.Updater.FullVersion, StringComparison.OrdinalIgnoreCase))
{
    // The script ran but the old files are still here: say so instead of looking like nothing happened.
    SoundSocket.Update.Updater.UpdateProblem =
        $"The update to v{updatedTo} didn't finish, so this is still v{SoundSocket.Update.Updater.FullVersion}. Close SoundSocket and run the installer to update.";
    Log.Error(SoundSocket.Update.Updater.UpdateProblem + $" Details: {SoundSocket.Update.Updater.ScriptLog}");
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
builder.WebHost.UseUrls($"http://127.0.0.1:{settings.Port}");
builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1";
builder.Logging.ClearProviders();

var app = builder.Build();

// Websites you visit can't control SoundSocket: every change needs this header,
// and browsers won't let other sites send it.
app.Use(async (ctx, next) =>
{
    if (!HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path.StartsWithSegments("/api")
        && ctx.Request.Headers["X-SoundSocket"] != "1")
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    await next();
});

app.UseDefaultFiles();
// "no-cache": the window always checks for new files, so after an update it never shows the old version.
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache" });

var state = new AppState(store, settings, BackendFactory.Create());
Endpoints.Map(app, state, app.Lifetime);

IDisposable? tray = null;

app.Lifetime.ApplicationStarted.Register(() =>
{
    try { state.Start(); }
    catch (Exception e) { Log.Error($"Engine failed to start: {e}"); }

    // The window belongs to this process, so after an update the old window has already closed
    // and the new one opens its own.
    if (!background) WebShell.OpenWindow(url);

    if (OperatingSystem.IsWindows())
    {
        try
        {
            tray = new SoundSocket.Platform.TrayIcon(new(
                Open: () => WebShell.OpenWindow(url),
                ToggleMuteAll: () => state.RunAction(HotkeyActions.MuteAll, null),
                IsMuted: () => state.Settings.MuteAll,
                RestartEngine: () => state.RestartEngine(),
                Quit: () => app.Lifetime.StopApplication()));
        }
        catch (Exception e) { Log.Warn($"Tray icon failed: {e.Message}"); }
    }

    if (state.Settings.CheckUpdatesOnStart) _ = state.Updater.CheckAsync();
    InstallInfo.RefreshWindowsVersion(state.Updater.Status.Current);
    Log.Info($"Ready at {url}");
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    Log.Info("Shutting down.");
    tray?.Dispose();
    WebShell.Close();
    // Safety net: if anything hangs while closing, end the process anyway so updates can replace the files.
    // (Kill, not Environment.Exit: Exit waits for this same shutdown and can hang with it.)
    new Thread(() => { Thread.Sleep(8000); Log.Warn("Shutdown took too long; forcing exit."); System.Diagnostics.Process.GetCurrentProcess().Kill(); })
    { IsBackground = true }.Start();
    state.Dispose();
});

try
{
    await app.RunAsync();
}
catch (IOException e)
{
    Log.Error($"Couldn't start the web page on port {settings.Port}: {e.Message}. Change \"port\" in {store.FilePath}.");
    return 1;
}
return 0;
