using SoundSocket.Engine;
using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Api;

public static class Endpoints
{
    private static readonly string Instance = Guid.NewGuid().ToString("n");

    public sealed record ActionRequest(string Action, string? Target);
    public sealed record NameRequest(string Name);
    public sealed record HoldRequest(string Action, string? Target, bool Down);

    public static void Map(WebApplication app, AppState state, IHostApplicationLifetime lifetime)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/ping", () => Results.Json(new { app = "SoundSocket", version = state.Updater.Status.Current }));

        api.MapGet("/state", () => Results.Json(new
        {
            version = state.Updater.Status.Current,
            instance = Instance,          // changes every time SoundSocket starts: open windows reload
            updateProblem = SoundSocket.Update.Updater.UpdateProblem,
            revision = state.Revision,
            platform = state.Backend.Name,
            engine = new
            {
                running = state.Engine.Running,
                errors = state.Engine.NodeErrors,
                recording = state.Engine.IsRecording,
                recordings = state.Engine.CurrentRecordings,
            },
            hotkeysGlobal = state.Hotkeys.IsGlobal,
            restartPending = RestartReminder.Pending,
            hotkeyProblems = state.HotkeyProblems,
            virtualDeviceProblems = state.VirtualDeviceProblems,
            update = state.Updater.Status,
        }));

        api.MapGet("/devices", () =>
        {
            var b = state.Backend;
            // If the sound system can't be reached, still answer (empty lists), so the window loads.
            static T Try<T>(Func<T> f, T fallback) { try { return f(); } catch (Exception e) { Log.Warn($"Listing devices: {e.Message}"); return fallback; } }
            return Results.Json(new
            {
                inputs = Try(() => b.GetInputs(), []),
                outputs = Try(() => b.GetOutputs(), []),
                loopbacks = Try(() => b.GetLoopbacks(), []),
                apps = Try(() => b.GetApps(), []),
                supportsAppCapture = b.SupportsAppCapture,
                supportsVirtualDevices = b.SupportsVirtualDevices,
                isWindows = OperatingSystem.IsWindows(),
                osBuild = Environment.OSVersion.Version.Build,
                vbCable = OperatingSystem.IsWindows() && b is SoundSocket.Audio.Windows.WasapiBackend w && w.FindVbCable() != null,
                // VB-Cable's real device name, e.g. "CABLE Input (VB-Audio Virtual Cable)"
                vbCableName = OperatingSystem.IsWindows() && b is SoundSocket.Audio.Windows.WasapiBackend w2 ? w2.FindVbCable()?.Name : null,
                vbCablePackage = OperatingSystem.IsWindows() && SoundSocket.Audio.Windows.VbCable.HasPackage,
            });
        });

        api.MapGet("/settings", () => Results.Json(state.Settings, SettingsStore.Json));

        // ?base= is the last revision the window had seen (see AppState.UpdateFromWindow).
        api.MapPut("/settings", async (HttpRequest req, int? @base) =>
        {
            AppSettings? s;
            try { s = await req.ReadFromJsonAsync<AppSettings>(SettingsStore.Json); }
            catch (System.Text.Json.JsonException e) { return Results.BadRequest($"Settings couldn't be read: {e.Message}"); }
            if (s == null) return Results.BadRequest("No settings sent.");
            bool rebased = state.UpdateFromWindow(s, @base);
            return Results.Json(new { ok = true, revision = state.Revision, rebased });
        });

        api.MapGet("/meters", () => Results.Json(state.Engine.ReadMeters()));

        api.MapGet("/spectrum", () => Results.Json(state.Engine.ReadSpectra()));
        // Expert views (polled only while they're open)
        api.MapGet("/pedal/{id}/eq", (string id, int? bands) =>
        {
            var v = state.Engine.ReadEqView(id, Math.Clamp(bands ?? 120, 16, 240));
            return v is { } x ? Results.Json(new { before = x.Before, after = x.After, gains = x.Gains }) : Results.Json(new { });
        });
        api.MapGet("/pedal/{id}/meter", (string id) => Results.Json(state.Engine.ReadPedalMeter(id) ?? new { }));

        api.MapPost("/engine/restart", () => Results.Json(new { message = state.RunAction(HotkeyActions.Restart, null) }));

        api.MapPost("/action", (ActionRequest r) => Results.Json(new { message = state.RunAction(r.Action, r.Target) }));

        // Push-to-talk from the window (key down / key up)
        api.MapPost("/hold", (HoldRequest r) => Results.Json(new { message = state.Hold(r.Action, r.Target, r.Down) }));

        // ---- Soundboard clips: the window converts your file to 48 kHz WAV and uploads it ----
        api.MapPost("/sounds", async (HttpRequest req) =>
        {
            if (req.ContentLength is > SoundStore.MaxBytes) return Results.BadRequest("That sound is too long (about 2½ minutes max).");
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms);
            try
            {
                var (file, seconds) = SoundStore.Save(ms.ToArray());
                return Results.Json(new { file, seconds });
            }
            catch (Exception e) { return Results.BadRequest(e.Message); }
        });

        api.MapPost("/recordings/open", () =>
        {
            var s = state.Settings;
            BrowserLauncher.OpenFolder(string.IsNullOrWhiteSpace(s.RecordingsFolder) ? AppPaths.DefaultRecordingsDir : s.RecordingsFolder!);
            return Results.Json(new { ok = true });
        });

        api.MapGet("/update/check", async () => Results.Json(await state.Updater.CheckAsync()));

        api.MapPost("/update/apply", async () =>
        {
            var ok = await state.Updater.ApplyAsync();
            if (ok)
            {
                // Give the browser a moment to get the answer, then close so the files can be swapped.
                _ = Task.Run(async () => { await Task.Delay(800); lifetime.StopApplication(); });
            }
            return Results.Json(new { ok, error = state.Updater.Status.Error });
        });

        api.MapPost("/quit", () =>
        {
            _ = Task.Run(async () => { await Task.Delay(300); lifetime.StopApplication(); });
            return Results.Json(new { ok = true });
        });

        // ---- VB-Cable (Windows) ----
        api.MapPost("/vbcable/install", async () =>
        {
            if (!OperatingSystem.IsWindows()) return Results.BadRequest("Windows only.");
            return Results.Json(new { message = await SoundSocket.Audio.Windows.VbCable.InstallAsync() });
        });

        api.MapPost("/system/restart", () =>
        {
            RestartReminder.RestartNow();
            return Results.Json(new { message = "Your PC will restart in 10 seconds." });
        });

        // MIDI: controllers plugged in, connection status, and the last message (for "Learn").
        api.MapGet("/midi", () =>
        {
            var last = state.Midi.Last;
            return Results.Json(new
            {
                devices = MidiInputs.List(),
                status = state.Midi.Status,
                last = new { seq = last.Seq, kind = last.Kind, channel = last.Channel, number = last.Number, value = last.Value },
            });
        });

        // Opens the download page (when an update couldn't finish by itself).
        api.MapPost("/system/open-download", () =>
        {
            BrowserLauncher.OpenExternal("https://github.com/zck222142-dev/SoundSocket/releases/latest");
            return Results.Json(new { message = "Opened the download page." });
        });

        // Opens Windows' Sound settings (to pick the default speakers/mic).
        api.MapPost("/system/sound-settings", () =>
        {
            if (!OperatingSystem.IsWindows()) return Results.Json(new { message = "Only on Windows." });
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:sound") { UseShellExecute = true }); }
            catch (Exception e) { return Results.Json(new { message = $"Couldn't open Sound settings: {e.Message}" }); }
            return Results.Json(new { message = "Opened Sound settings." });
        });

        // ---- Discord mic plug-in (Windows) ----
        api.MapGet("/micplugin", () =>
        {
            if (!OperatingSystem.IsWindows())
                return Results.Json(new { supported = false, mics = Array.Empty<object>() });
            return Results.Json(new { supported = true, mics = SoundSocket.Audio.Windows.MicPlugin.Status(state.Backend) });
        });

        api.MapPost("/micplugin/{action}", async (string action, NameRequest r) =>
        {
            if (!OperatingSystem.IsWindows()) return Results.BadRequest("Windows only.");
            if (action is not ("install" or "uninstall")) return Results.NotFound();
            var message = await SoundSocket.Audio.Windows.MicPlugin.RunElevatedAsync(action, r.Name);
            // The Windows audio service restarted, so reconnect everything.
            await Task.Delay(1500);
            state.RestartEngine();
            return Results.Json(new { message });
        });

        api.MapGet("/paths", () => Results.Json(new
        {
            settings = Path.Combine(AppPaths.ConfigDir, "settings.json"),
            log = Log.FilePath,
            recordings = AppPaths.DefaultRecordingsDir,
            install = AppPaths.InstallDir,
        }));
    }
}
