using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Versioning;
using SoundSocket.Platform;

namespace SoundSocket.Audio.Windows;

/// <summary>
/// VB-Cable by VB-Audio (vb-cable.com). VB-CABLE is a donationware, all participations are welcome.
/// Their package ships unchanged next to SoundSocket (VBCable\vbcable.zip), as VB-Audio's licensing
/// allows, and is installed with their own setup program. This lets people who update with the
/// Update button install it too, not only people who use SoundSocket-Setup.exe.
/// </summary>
[SupportedOSPlatform("windows")]
public static class VbCable
{
    public static string PackagePath => Path.Combine(AppPaths.InstallDir, "VBCable", "vbcable.zip");

    public static bool HasPackage => File.Exists(PackagePath);

    /// <summary>Unpacks VB-Audio's package and runs their setup as admin. Returns a message for the user.</summary>
    public static async Task<string> InstallAsync()
    {
        if (!HasPackage) return "VB-Cable's package isn't included in this copy of SoundSocket. Get it from vb-cable.com.";

        var dir = Path.Combine(Path.GetTempPath(), "soundsocket-vbcable-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        ZipFile.ExtractToDirectory(PackagePath, dir);

        var exeName = Environment.Is64BitOperatingSystem ? "VBCABLE_Setup_x64.exe" : "VBCABLE_Setup.exe";
        var exe = Directory.GetFiles(dir, exeName, SearchOption.AllDirectories).FirstOrDefault();
        if (exe == null) return $"{exeName} wasn't found in the VB-Cable package.";

        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "-i -h")
            {
                UseShellExecute = true,
                Verb = "runas", // their driver setup needs admin
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });
            if (p != null)
            {
                var exited = p.WaitForExitAsync();
                await Task.WhenAny(exited, Task.Delay(TimeSpan.FromMinutes(3)));
            }
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return "You said no to the admin prompt, so VB-Cable wasn't installed.";
        }
        Log.Info("VB-Cable setup finished.");
        RestartReminder.Set("Restart your PC to finish installing VB-Cable.");
        return "VB-Cable's setup finished. Restart your PC to finish, then pick \"CABLE Output\" as your mic in Discord.";
    }
}
