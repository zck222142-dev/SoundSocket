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

bool background = args.Contains("--background");
bool updated = args.Contains("--updated");
int actionIdx = Array.IndexOf(args, "--action");

var store = new SettingsStore();
var settings = store.Load();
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

    // Only one SoundSocket at a time. If it's already running, just open its window.
    try
    {
        var ping = await probe.GetAsync(url + "api/ping");
        if (ping.IsSuccessStatusCode)
        {
            if (!background) BrowserLauncher.Open(url);
            return 0;
        }
    }
    catch { /* not running */ }
}

Log.Info($"SoundSocket {SoundSocket.Update.Updater.CurrentVersion} starting{(updated ? " (just updated)" : "")}.");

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
app.UseStaticFiles();

var state = new AppState(store, settings, BackendFactory.Create());
Endpoints.Map(app, state, app.Lifetime);

IDisposable? tray = null;

app.Lifetime.ApplicationStarted.Register(() =>
{
    try { state.Start(); }
    catch (Exception e) { Log.Error($"Engine failed to start: {e}"); }

    // After an update the old window reloads itself, so don't open a second one.
    if (!background && !updated) BrowserLauncher.Open(url);

    if (OperatingSystem.IsWindows())
    {
        try
        {
            tray = new SoundSocket.Platform.TrayIcon(new(
                Open: () => BrowserLauncher.Open(url),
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
    // Safety net: if anything hangs while closing, end the process anyway so updates can replace the files.
    new Thread(() => { Thread.Sleep(8000); Log.Warn("Shutdown took too long; forcing exit."); Environment.Exit(0); })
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
