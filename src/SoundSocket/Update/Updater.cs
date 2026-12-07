using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Serialization;
using SoundSocket.Platform;

namespace SoundSocket.Update;

public sealed class UpdateStatus
{
    public string Current { get; set; } = "";
    public string? Latest { get; set; }
    public bool Available { get; set; }
    public string? Notes { get; set; }
    public string? Error { get; set; }
    public bool Busy { get; set; }
    public string? Stage { get; set; }
    public DateTime? CheckedAt { get; set; }
}

/// <summary>
/// One-press updates from the public GitHub releases of zck222142-dev/soundsocket.
/// Download → unpack next to the app → a tiny script swaps the files after SoundSocket closes → reopens.
/// </summary>
public sealed class Updater
{
    public const string Repo = "zck222142-dev/soundsocket";

    private readonly HttpClient _http;
    private readonly object _lock = new();
    private ReleaseInfo? _latest;

    public UpdateStatus Status { get; } = new();

    public Updater()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"SoundSocket/{CurrentVersion}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        Status.Current = CurrentVersion.ToString(3);
    }

    public static Version CurrentVersion
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return ParseVersion(info) ?? new Version(0, 0, 0);
        }
    }

    /// <summary>"v1.2.3", "1.2.3+abc", "1.2.3-beta" → 1.2.3</summary>
    public static Version? ParseVersion(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().TrimStart('v', 'V');
        int cut = s.IndexOfAny(['+', '-', ' ']);
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s, out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    /// <summary>True when SoundSocket was installed from the .deb package (lives in /opt, owned by root).</summary>
    public static bool IsDebInstall =>
        OperatingSystem.IsLinux() && File.Exists("/var/lib/dpkg/info/soundsocket.list")
        && AppPaths.InstallDir.TrimEnd('/').Equals("/opt/soundsocket", StringComparison.Ordinal);

    /// <summary>The release file name for this computer.</summary>
    public static string AssetName =>
        OperatingSystem.IsWindows() ? "SoundSocket-win-x64.zip"
        : IsDebInstall ? "SoundSocket-linux-x64.deb"
        : "SoundSocket-linux-x64.tar.gz";

    public async Task<UpdateStatus> CheckAsync()
    {
        lock (_lock)
        {
            if (Status.Busy) return Status;
            Status.Busy = true;
            Status.Stage = "Checking…";
        }
        try
        {
            var rel = await _http.GetFromJsonAsync<ReleaseInfo>($"https://api.github.com/repos/{Repo}/releases/latest");
            if (rel == null) throw new InvalidOperationException("No release info.");
            // Use the tag (v1.2.3); if that isn't a version, try the release title.
            var latest = ParseVersion(rel.TagName) ?? ParseVersion(rel.Name?.Replace("SoundSocket", "").Trim());
            _latest = rel;
            Status.Latest = latest?.ToString(3) ?? rel.TagName;
            Status.Notes = rel.Body;
            Status.Available = latest != null && latest > CurrentVersion && rel.Assets.Any(a => a.Name == AssetName);
            Status.Error = null;
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            Status.Error = "No releases published yet.";
            Status.Available = false;
        }
        catch (Exception e)
        {
            Status.Error = $"Couldn't check for updates: {e.Message}";
        }
        finally
        {
            Status.CheckedAt = DateTime.Now;
            Status.Busy = false;
            Status.Stage = null;
        }
        return Status;
    }

    /// <summary>
    /// Downloads and stages the update, then starts the swap script.
    /// After this returns true, the app must exit so the files can be replaced.
    /// </summary>
    public async Task<bool> ApplyAsync()
    {
        if (_latest == null || !Status.Available) await CheckAsync();
        var rel = _latest;
        var asset = rel?.Assets.FirstOrDefault(a => a.Name == AssetName);
        if (rel == null || asset == null || !Status.Available)
        {
            Status.Error ??= "No update available.";
            return false;
        }

        lock (_lock)
        {
            if (Status.Busy) return false;
            Status.Busy = true;
        }
        try
        {
            var installDir = AppPaths.InstallDir.TrimEnd(Path.DirectorySeparatorChar);
            if (IsDebInstall)
            {
                await ApplyDebAsync(asset.BrowserDownloadUrl, installDir);
                return true;
            }
            if (!CanWrite(installDir))
                throw new InvalidOperationException($"SoundSocket can't write to {installDir}. Move it to a folder you own (like Documents or your home folder).");

            var work = Path.Combine(Path.GetTempPath(), "soundsocket-update");
            if (Directory.Exists(work)) Directory.Delete(work, true);
            var staging = Path.Combine(work, "files");
            Directory.CreateDirectory(staging);
            var archive = Path.Combine(work, asset.Name);

            Status.Stage = "Downloading…";
            await using (var src = await _http.GetStreamAsync(asset.BrowserDownloadUrl))
            await using (var dst = File.Create(archive))
                await src.CopyToAsync(dst);

            Status.Stage = "Unpacking…";
            if (archive.EndsWith(".zip")) ZipFile.ExtractToDirectory(archive, staging);
            else
            {
                await using var fs = File.OpenRead(archive);
                await using var gz = new GZipStream(fs, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(gz, staging, overwriteFiles: true);
            }

            // If the archive has a single top folder, use what's inside it.
            var entries = Directory.GetFileSystemEntries(staging);
            if (entries.Length == 1 && Directory.Exists(entries[0])) staging = entries[0];

            var exeName = OperatingSystem.IsWindows() ? "SoundSocket.exe" : "SoundSocket";
            if (!File.Exists(Path.Combine(staging, exeName)))
                throw new InvalidOperationException("The downloaded update looks broken (no SoundSocket program inside).");

            Status.Stage = "Restarting…";
            StartSwapScript(work, staging, installDir, exeName);
            return true;
        }
        catch (Exception e)
        {
            Status.Error = e.Message;
            Status.Stage = null;
            Log.Error($"Update failed: {e}");
            return false;
        }
        finally
        {
            Status.Busy = false;
        }
    }

    /// <summary>
    /// Linux .deb installs: download the new package, then after SoundSocket closes, install it with
    /// the system's package tool (Linux shows a password box) and reopen SoundSocket.
    /// </summary>
    private async Task ApplyDebAsync(string url, string installDir)
    {
        var work = Path.Combine(Path.GetTempPath(), "soundsocket-update");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var deb = Path.Combine(work, "soundsocket.deb");

        Status.Stage = "Downloading…";
        await using (var src = await _http.GetStreamAsync(url))
        await using (var dst = File.Create(deb))
            await src.CopyToAsync(dst);

        if (!File.Exists("/usr/bin/pkexec"))
            throw new InvalidOperationException($"Can't ask for your password here. Install the update by hand: sudo apt install {deb}");

        Status.Stage = "Restarting…";
        int pid = Environment.ProcessId;
        var script = Path.Combine(work, "update.sh");
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            $"while kill -0 {pid} 2>/dev/null; do sleep 0.5; done\n" +
            // apt also installs anything new the package needs; fall back to dpkg if apt isn't there.
            $"pkexec sh -c 'apt-get install -y --allow-downgrades \"{deb}\" || dpkg -i \"{deb}\"'\n" +
            // Reopen SoundSocket either way (even if the password box was cancelled).
            $"nohup \"{installDir}/SoundSocket\" --updated >/dev/null 2>&1 &\n");
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = work };
        psi.ArgumentList.Add(script);
        Process.Start(psi);
    }

    private static void StartSwapScript(string work, string staging, string installDir, string exeName)
    {
        int pid = Environment.ProcessId;
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(work, "update.cmd");
            File.WriteAllText(script,
                "@echo off\r\n" +
                ":wait\r\n" +
                $"tasklist /FI \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul && (timeout /t 1 /nobreak >nul & goto wait)\r\n" +
                $"robocopy \"{staging}\" \"{installDir}\" /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul\r\n" +
                $"start \"\" \"{Path.Combine(installDir, exeName)}\" --updated\r\n");
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = work,
            });
        }
        else
        {
            var script = Path.Combine(work, "update.sh");
            File.WriteAllText(script,
                "#!/bin/sh\n" +
                $"while kill -0 {pid} 2>/dev/null; do sleep 0.5; done\n" +
                $"cp -a \"{staging}/.\" \"{installDir}/\"\n" +
                $"chmod +x \"{installDir}/{exeName}\"\n" +
                $"nohup \"{installDir}/{exeName}\" --updated >/dev/null 2>&1 &\n");
            var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = work };
            psi.ArgumentList.Add(script);
            Process.Start(psi);
        }
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            var test = Path.Combine(dir, ".soundsocket-write-test");
            File.WriteAllText(test, "ok");
            File.Delete(test);
            return true;
        }
        catch { return false; }
    }

    private sealed class ReleaseInfo
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("assets")] public List<ReleaseAsset> Assets { get; set; } = [];
    }

    private sealed class ReleaseAsset
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = "";
    }
}
