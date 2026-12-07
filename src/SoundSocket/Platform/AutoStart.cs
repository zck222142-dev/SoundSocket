using System.Diagnostics;
using Microsoft.Win32;

namespace SoundSocket.Platform;

/// <summary>Optional "start when I log in".</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SoundSocket";

    private static string LinuxDesktopFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) is { Length: > 0 } c
            ? c : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
            "autostart", "soundsocket.desktop");

    public static void Apply(bool enabled)
    {
        try
        {
            var command = $"\"{AppPaths.ExePath}\" --background";
            if (OperatingSystem.IsWindows())
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (enabled) key.SetValue(ValueName, command);
                else if (key.GetValue(ValueName) != null) key.DeleteValue(ValueName);
            }
            else if (OperatingSystem.IsLinux())
            {
                if (enabled)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LinuxDesktopFile)!);
                    File.WriteAllText(LinuxDesktopFile,
                        "[Desktop Entry]\nType=Application\nName=SoundSocket\nComment=Audio routing\n" +
                        $"Exec={command}\nX-GNOME-Autostart-enabled=true\nTerminal=false\n");
                }
                else if (File.Exists(LinuxDesktopFile)) File.Delete(LinuxDesktopFile);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't change auto start: {e.Message}");
        }
    }
}

public static class BrowserLauncher
{
    /// <summary>
    /// Opens the SoundSocket window. Uses Edge / Chrome "app mode" when available so it looks like
    /// its own window (no tabs or address bar), otherwise the normal browser.
    /// </summary>
    public static void Open(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var edge in new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
                })
                {
                    if (File.Exists(edge))
                    {
                        Process.Start(new ProcessStartInfo(edge, $"--app={url} --window-size=1280,800") { UseShellExecute = false });
                        return;
                    }
                }
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsLinux())
            {
                foreach (var b in new[] { "microsoft-edge", "google-chrome", "chromium", "chromium-browser" })
                {
                    if (FindOnPath(b) is { } path)
                    {
                        Process.Start(new ProcessStartInfo(path, $"--app={url}") { UseShellExecute = false });
                        return;
                    }
                }
                Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't open the window: {e.Message}. Open {url} in a browser.");
        }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false });
            else Process.Start(new ProcessStartInfo("xdg-open", path) { UseShellExecute = false });
        }
        catch (Exception e) { Log.Warn($"Couldn't open folder: {e.Message}"); }
    }

    private static string? FindOnPath(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':'))
        {
            var p = Path.Combine(dir, exe);
            if (File.Exists(p)) return p;
        }
        return null;
    }
}

/// <summary>Keeps the version shown in Windows' "Installed apps" list correct after a self-update.</summary>
public static class InstallInfo
{
    public static void RefreshWindowsVersion(string version)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundSocket", writable: true);
            if (key == null) return; // not installed with the installer
            var location = key.GetValue("InstallLocation") as string;
            if (location == null || !string.Equals(Path.GetFullPath(location).TrimEnd('\\'), AppPaths.InstallDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            if (key.GetValue("DisplayVersion") as string != version) key.SetValue("DisplayVersion", version);
        }
        catch { }
    }
}
