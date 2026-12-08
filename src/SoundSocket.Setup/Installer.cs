using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace SoundSocket.Setup;

public sealed record InstallOptions(bool DesktopShortcut, bool StartWithWindows, bool VbCable = false);

/// <summary>
/// Installs SoundSocket for the current user into %LOCALAPPDATA%\Programs\SoundSocket
/// (no admin needed, and the app can update itself there).
/// </summary>
public static class Installer
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundSocket";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SoundSocket");
    public static string AppExe => Path.Combine(InstallDir, "SoundSocket.exe");
    public static string UninstallerExe => Path.Combine(InstallDir, "uninstall.exe");
    public static string SettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundSocket");
    public static string SettingsFile => Path.Combine(SettingsDir, "settings.json");
    public static string StartMenuLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "SoundSocket.lnk");
    public static string DesktopLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "SoundSocket.lnk");

    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            int cut = v.IndexOf('+');
            return cut >= 0 ? v[..cut] : v;
        }
    }

    public static bool HasPayload => Assembly.GetExecutingAssembly().GetManifestResourceInfo("payload.zip") != null;

    // ---- VB-Cable (by VB-Audio, vb-cable.com) ----
    // VB-CABLE is a donationware, all participations are welcome.
    // Their package is included unchanged and installed with their own setup program, as their
    // licensing page allows (https://vb-audio.com/Services/licensing.htm).
    public const string VbCableCredit = "VB-CABLE is a donationware, all participations are welcome. (vb-cable.com)";

    public static bool HasVbCable => Assembly.GetExecutingAssembly().GetManifestResourceInfo("vbcable.zip") != null;

    /// <summary>True if a VB-Cable playback device already exists on this PC.</summary>
    public static bool VbCableInstalled
    {
        get
        {
            try
            {
                using var render = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render");
                if (render == null) return false;
                foreach (var ep in render.GetSubKeyNames())
                {
                    using var props = render.OpenSubKey(ep + @"\Properties");
                    if (props == null) continue;
                    foreach (var name in props.GetValueNames())
                        if (props.GetValue(name) is string v && v.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase))
                            return true;
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// Unpacks VB-Audio's package as-is and runs their setup (Windows shows an admin prompt).
    /// Returns a message for the user.
    /// </summary>
    public static string InstallVbCable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "soundsocket-vbcable-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("vbcable.zip")
                       ?? throw new InvalidOperationException("VB-Cable isn't included in this setup file."))
        using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            zip.ExtractToDirectory(dir);

        var exeName = Environment.Is64BitOperatingSystem ? "VBCABLE_Setup_x64.exe" : "VBCABLE_Setup.exe";
        var exe = Directory.GetFiles(dir, exeName, SearchOption.AllDirectories).FirstOrDefault()
                  ?? throw new InvalidOperationException($"{exeName} wasn't found in the VB-Cable package.");
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "-i -h")
            {
                UseShellExecute = true,
                Verb = "runas", // their driver setup needs admin
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });
            p?.WaitForExit(180_000);
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return "VB-Cable was skipped (the admin prompt was declined).";
        }
        // Same reminder file the app reads, so SoundSocket keeps reminding until the PC restarts.
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(Path.Combine(SettingsDir, "restart-pending.txt"), "Restart your PC to finish installing VB-Cable.");
        }
        catch { }
        return VbCableInstalled
            ? "VB-Cable is installed. Restart your PC to finish setting it up."
            : "VB-Cable's setup ran. Restart your PC, then check that \"CABLE Input\" shows up in your sound devices.";
    }

    public static void RestartPc()
    {
        Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 10 /c \"Restarting to finish installing VB-Cable for SoundSocket.\"")
        { UseShellExecute = false, CreateNoWindow = true });
    }

    public static string? InstalledVersion
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return File.Exists(AppExe) ? key?.GetValue("DisplayVersion") as string ?? "?" : null;
        }
    }

    public static bool DesktopShortcutExists => File.Exists(DesktopLink);

    public static bool StartsWithWindows
    {
        get
        {
            try
            {
                if (!File.Exists(SettingsFile)) return false;
                return JsonNode.Parse(File.ReadAllText(SettingsFile))?["autoStart"]?.GetValue<bool>() ?? false;
            }
            catch { return false; }
        }
    }

    public static void Install(InstallOptions opts, IProgress<(int Percent, string Text)> progress)
    {
        progress.Report((2, "Closing SoundSocket if it's open…"));
        CloseRunningApp();

        progress.Report((5, "Copying files…"));
        Directory.CreateDirectory(InstallDir);
        var root = Path.GetFullPath(InstallDir) + Path.DirectorySeparatorChar;
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
                            ?? throw new InvalidOperationException("This setup file is missing SoundSocket's files. Download it again."))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            int total = Math.Max(1, zip.Entries.Count), done = 0;
            foreach (var entry in zip.Entries)
            {
                var dest = Path.GetFullPath(Path.Combine(InstallDir, entry.FullName));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // never write outside the folder
                if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(dest); }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    Retry(() => entry.ExtractToFile(dest, overwrite: true));
                }
                done++;
                progress.Report((5 + 80 * done / total, $"Copying files… ({done}/{total})"));
            }
        }

        progress.Report((88, "Adding shortcuts…"));
        var self = Environment.ProcessPath;
        if (self != null && !string.Equals(Path.GetFullPath(self), Path.GetFullPath(UninstallerExe), StringComparison.OrdinalIgnoreCase))
            Retry(() => File.Copy(self, UninstallerExe, overwrite: true));

        Directory.CreateDirectory(Path.GetDirectoryName(StartMenuLink)!);
        ShellLink.Create(StartMenuLink, AppExe, InstallDir, "Send any audio anywhere on your PC");
        if (opts.DesktopShortcut) ShellLink.Create(DesktopLink, AppExe, InstallDir, "Send any audio anywhere on your PC");
        else if (File.Exists(DesktopLink)) File.Delete(DesktopLink);

        progress.Report((94, "Registering with Windows…"));
        RegisterUninstaller();
        SetStartWithWindows(opts.StartWithWindows);

        progress.Report((100, "Done!"));
    }

    public static void Launch()
    {
        Process.Start(new ProcessStartInfo(AppExe) { UseShellExecute = true, WorkingDirectory = InstallDir });
    }

    public static void Uninstall(bool deleteSettings)
    {
        CloseRunningApp();

        TryDelete(StartMenuLink);
        TryDelete(DesktopLink);
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (run?.GetValue("SoundSocket") != null) run.DeleteValue("SoundSocket");
        }
        catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }

        // Delete everything except this running uninstaller, then remove the folder after we exit.
        var self = Environment.ProcessPath ?? "";
        if (Directory.Exists(InstallDir))
        {
            foreach (var f in Directory.GetFiles(InstallDir, "*", SearchOption.AllDirectories))
                if (!string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) TryDelete(f);
        }
        if (deleteSettings) { try { Directory.Delete(SettingsDir, true); } catch { } }

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 3 >nul & rmdir /s /q \"{InstallDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        });
    }

    /// <summary>Asks a running SoundSocket to quit, then makes sure it's gone.</summary>
    private static void CloseRunningApp()
    {
        int port = 8417;
        try
        {
            if (File.Exists(SettingsFile) && JsonNode.Parse(File.ReadAllText(SettingsFile))?["port"]?.GetValue<int>() is int p and > 0)
                port = p;
        }
        catch { }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/quit");
            req.Headers.Add("X-SoundSocket", "1");
            http.Send(req);
        }
        catch { /* not running */ }

        var deadline = DateTime.Now.AddSeconds(6);
        while (DateTime.Now < deadline)
        {
            var procs = Process.GetProcessesByName("SoundSocket");
            if (procs.Length == 0) return;
            foreach (var p in procs) p.Dispose();
            Thread.Sleep(300);
        }
        foreach (var p in Process.GetProcessesByName("SoundSocket"))
        {
            try { p.Kill(); p.WaitForExit(3000); } catch { }
            p.Dispose();
        }
    }

    private static void RegisterUninstaller()
    {
        long bytes = 0;
        try { bytes = Directory.GetFiles(InstallDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); } catch { }

        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "SoundSocket");
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", "zck222142-dev");
        key.SetValue("DisplayIcon", AppExe);
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("UninstallString", $"\"{UninstallerExe}\" --uninstall");
        key.SetValue("URLInfoAbout", "https://github.com/zck222142-dev/soundsocket");
        key.SetValue("HelpLink", "https://github.com/zck222142-dev/soundsocket/issues");
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        key.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>
    /// SoundSocket keeps "start with Windows" in its own settings and applies it when it runs,
    /// so we set it there (and also set the Run entry now in case the app isn't opened).
    /// </summary>
    private static void SetStartWithWindows(bool on)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            JsonObject obj = new();
            if (File.Exists(SettingsFile))
            {
                try { obj = JsonNode.Parse(File.ReadAllText(SettingsFile)) as JsonObject ?? new JsonObject(); } catch { }
            }
            obj["autoStart"] = on;
            File.WriteAllText(SettingsFile, obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }

        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) run.SetValue("SoundSocket", $"\"{AppExe}\" --background");
            else if (run.GetValue("SoundSocket") != null) run.DeleteValue("SoundSocket");
        }
        catch { }
    }

    private static void Retry(Action a)
    {
        for (int i = 0; ; i++)
        {
            try { a(); return; }
            catch (IOException) when (i < 40) { Thread.Sleep(500); }
            catch (UnauthorizedAccessException) when (i < 40) { Thread.Sleep(500); }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

/// <summary>Creates .lnk shortcuts using Windows' own ShellLink object.</summary>
internal static class ShellLink
{
    public static void Create(string linkPath, string target, string workingDir, string description)
    {
        var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), throwOnError: true)!;
        var link = (IShellLinkW)Activator.CreateInstance(type)!;
        try
        {
            link.SetPath(target);
            link.SetWorkingDirectory(workingDir);
            link.SetDescription(description);
            link.SetIconLocation(target, 0);
            ((IPersistFile)link).Save(linkPath, true);
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    // Method order must match the Windows header (shobjidl_core.h).
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr findData, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int cch, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relPath, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
