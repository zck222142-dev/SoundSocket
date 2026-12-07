using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using SoundSocket.Platform;

namespace SoundSocket.Audio.Windows;

/// <summary>
/// Installs / removes the mic plug-in. Runs as admin, started by SoundSocket with
/// "--mic-plugin install|uninstall &lt;deviceId&gt;". Everything it changes is backed up first, and
/// uninstall puts it all back.
/// </summary>
[SupportedOSPlatform("windows")]
public static class MicPluginInstaller
{
    private const string IidAudioProcessingObject = "{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}";
    private const string DisableSysFx = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5"; // "audio enhancements off"
    private const string BackupRoot = @"SOFTWARE\SoundSocket\MicPlugin";
    private const string None = "<none>";

    public static int Run(string action, string deviceId)
    {
        string message;
        int code = 0;
        try
        {
            message = action switch
            {
                "install" => Install(deviceId),
                "uninstall" => Uninstall(deviceId),
                _ => throw new ArgumentException($"Unknown action {action}"),
            };
        }
        catch (Exception e)
        {
            message = $"Couldn't {action} the mic plug-in: {e.Message}";
            code = 1;
            Log.Error(e.ToString());
        }
        Log.Info(message);
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            File.WriteAllText(Path.Combine(AppPaths.ConfigDir, "micplugin-result.txt"), message);
        }
        catch { }
        return code;
    }

    private static string Install(string deviceId)
    {
        var guid = MicPlugin.EndpointGuid(deviceId);
        var source = Path.Combine(AppPaths.InstallDir, "MicPlugin", "SoundSocketMic.dll");
        if (!File.Exists(source)) throw new FileNotFoundException("The plug-in file is missing from SoundSocket's folder. Reinstall SoundSocket.");

        // 1) Copy the DLL somewhere the audio engine can read. A new name per build, because Windows
        //    may still have the old one loaded.
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)))[..10].ToLowerInvariant();
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoundSocket Mic Plugin");
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, $"SoundSocketMic-{hash}.dll");
        if (!File.Exists(dll)) File.Copy(source, dll);
        foreach (var old in Directory.GetFiles(dir, "SoundSocketMic-*.dll"))
            if (!old.Equals(dll, StringComparison.OrdinalIgnoreCase)) try { File.Delete(old); } catch { /* still loaded */ }

        // 2) Register it (COM + audio engine).
        using (var clsid = Registry.LocalMachine.CreateSubKey($@"SOFTWARE\Classes\CLSID\{MicPlugin.Clsid}"))
        {
            clsid.SetValue("", "SoundSocket Mic");
            using var inproc = clsid.CreateSubKey("InprocServer32");
            inproc.SetValue("", dll);
            inproc.SetValue("ThreadingModel", "Both");
        }
        using (var apo = Registry.LocalMachine.CreateSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{MicPlugin.Clsid}"))
        {
            apo.SetValue("FriendlyName", "SoundSocket Mic");
            apo.SetValue("Copyright", "SoundSocket");
            apo.SetValue("MajorVersion", 1, RegistryValueKind.DWord);
            apo.SetValue("MinorVersion", 0, RegistryValueKind.DWord);
            apo.SetValue("Flags", 0xE, RegistryValueKind.DWord); // APO_FLAG_DEFAULT
            apo.SetValue("MinInputConnections", 1, RegistryValueKind.DWord);
            apo.SetValue("MaxInputConnections", 1, RegistryValueKind.DWord);
            apo.SetValue("MinOutputConnections", 1, RegistryValueKind.DWord);
            apo.SetValue("MaxOutputConnections", 1, RegistryValueKind.DWord);
            apo.SetValue("MaxInstances", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            apo.SetValue("NumAPOInterfaces", 1, RegistryValueKind.DWord);
            apo.SetValue("APOInterface0", IidAudioProcessingObject);
        }

        // 3) Put it on the mic. Windows protects these keys, so take ownership first.
        var endpoint = $@"{MicPlugin.CaptureRoot}\{guid}";
        Security.GrantAdmins(endpoint);
        using (var ep = Registry.LocalMachine.OpenSubKey(endpoint, writable: true) ?? throw new InvalidOperationException("That mic wasn't found."))
        {
            foreach (var sub in new[] { "FxProperties", "Properties" })
                if (ep.OpenSubKey(sub) is { } k) { k.Dispose(); Security.GrantAdmins($@"{endpoint}\{sub}"); }
        }

        using var backup = Registry.LocalMachine.CreateSubKey($@"{BackupRoot}\{guid}");
        using (var fx = Registry.LocalMachine.CreateSubKey($@"{endpoint}\FxProperties"))
        {
            BackupValue(backup, "fx", fx, MicPlugin.EfxKey);
            BackupValue(backup, "fx", fx, MicPlugin.CompositeEfxKey);

            if (fx.GetValue(MicPlugin.CompositeEfxKey) is string[] list)
            {
                if (!list.Contains(MicPlugin.Clsid, StringComparer.OrdinalIgnoreCase))
                    fx.SetValue(MicPlugin.CompositeEfxKey, list.Append(MicPlugin.Clsid).ToArray(), RegistryValueKind.MultiString);
            }
            else if (fx.GetValue(MicPlugin.EfxKey) is string existing && !string.IsNullOrWhiteSpace(existing)
                     && !existing.Equals(MicPlugin.Clsid, StringComparison.OrdinalIgnoreCase))
            {
                // The mic already has its own effect: keep it and add ours after it.
                fx.SetValue(MicPlugin.CompositeEfxKey, new[] { existing, MicPlugin.Clsid }, RegistryValueKind.MultiString);
            }
            else
            {
                fx.SetValue(MicPlugin.EfxKey, MicPlugin.Clsid, RegistryValueKind.String);
            }
        }

        // 4) Make sure "audio enhancements" are on for this mic, or Windows skips effects.
        using (var props = Registry.LocalMachine.OpenSubKey($@"{endpoint}\Properties", writable: true))
        {
            if (props?.GetValue(DisableSysFx) is int off && off != 0)
            {
                BackupValue(backup, "props", props, DisableSysFx);
                props.SetValue(DisableSysFx, 0, RegistryValueKind.DWord);
            }
        }

        RestartAudio();
        return "The mic plug-in is installed. Add a 🔌 Virtual mic node set to this mic and wire your chain into it.";
    }

    private static string Uninstall(string deviceId)
    {
        var guid = MicPlugin.EndpointGuid(deviceId);
        var endpoint = $@"{MicPlugin.CaptureRoot}\{guid}";
        Security.GrantAdmins(endpoint);
        if (Registry.LocalMachine.OpenSubKey($@"{endpoint}\FxProperties") is { } k) { k.Dispose(); Security.GrantAdmins($@"{endpoint}\FxProperties"); }

        using (var backup = Registry.LocalMachine.OpenSubKey($@"{BackupRoot}\{guid}"))
        using (var fx = Registry.LocalMachine.OpenSubKey($@"{endpoint}\FxProperties", writable: true))
        {
            if (fx != null)
            {
                if (backup != null)
                {
                    RestoreValue(backup, "fx", fx, MicPlugin.EfxKey);
                    RestoreValue(backup, "fx", fx, MicPlugin.CompositeEfxKey);
                }
                else
                {
                    // No backup: just take ourselves out.
                    if (fx.GetValue(MicPlugin.EfxKey) is string s && s.Equals(MicPlugin.Clsid, StringComparison.OrdinalIgnoreCase))
                        fx.DeleteValue(MicPlugin.EfxKey);
                    if (fx.GetValue(MicPlugin.CompositeEfxKey) is string[] list)
                        fx.SetValue(MicPlugin.CompositeEfxKey, list.Where(x => !x.Equals(MicPlugin.Clsid, StringComparison.OrdinalIgnoreCase)).ToArray(), RegistryValueKind.MultiString);
                }
            }
            if (backup != null)
            {
                using var props = Registry.LocalMachine.OpenSubKey($@"{endpoint}\Properties", writable: true);
                if (props != null && backup.GetValue("props:" + DisableSysFx) != null) RestoreValue(backup, "props", props, DisableSysFx);
            }
        }
        try { Registry.LocalMachine.DeleteSubKeyTree($@"{BackupRoot}\{guid}", throwOnMissingSubKey: false); } catch { }

        // If no mic uses it anymore, unregister it completely.
        bool stillUsed = false;
        using (var backups = Registry.LocalMachine.OpenSubKey(BackupRoot))
            stillUsed = backups != null && backups.GetSubKeyNames().Length > 0;
        if (!stillUsed)
        {
            try { Registry.LocalMachine.DeleteSubKeyTree($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{MicPlugin.Clsid}", false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"SOFTWARE\Classes\CLSID\{MicPlugin.Clsid}", false); } catch { }
        }

        RestartAudio();
        return "The mic plug-in was removed. The mic is back to normal.";
    }

    private static void BackupValue(RegistryKey backup, string prefix, RegistryKey from, string name)
    {
        var key = $"{prefix}:{name}";
        if (backup.GetValue(key) != null) return; // keep the very first original
        var v = from.GetValue(name);
        switch (v)
        {
            case null: backup.SetValue(key, None); break;
            case string[] arr: backup.SetValue(key, arr, RegistryValueKind.MultiString); break;
            case int i: backup.SetValue(key, i, RegistryValueKind.DWord); break;
            default: backup.SetValue(key, v.ToString() ?? None); break;
        }
    }

    private static void RestoreValue(RegistryKey backup, string prefix, RegistryKey to, string name)
    {
        var v = backup.GetValue($"{prefix}:{name}");
        switch (v)
        {
            case null: break; // we never touched it
            case string s when s == None: if (to.GetValue(name) != null) to.DeleteValue(name); break;
            case string[] arr: to.SetValue(name, arr, RegistryValueKind.MultiString); break;
            case int i: to.SetValue(name, i, RegistryValueKind.DWord); break;
            case string s: to.SetValue(name, s, RegistryValueKind.String); break;
        }
    }

    /// <summary>Restarts the Windows audio service so it loads (or drops) the plug-in.</summary>
    private static void RestartAudio()
    {
        foreach (var args in new[] { "stop audiosrv /y", "start audiosrv" })
        {
            using var p = Process.Start(new ProcessStartInfo("net.exe", args) { UseShellExecute = false, CreateNoWindow = true });
            p?.WaitForExit(30000);
        }
    }

    /// <summary>Takes ownership of a protected registry key and gives Administrators full control.</summary>
    private static class Security
    {
        private const int SE_REGISTRY_KEY = 4;
        private const uint OWNER_SECURITY_INFORMATION = 1, DACL_SECURITY_INFORMATION = 4;
        private const uint GENERIC_ALL = 0x10000000;
        private const int GRANT_ACCESS = 1, TRUSTEE_IS_SID = 0, TRUSTEE_IS_WELL_KNOWN_GROUP = 5;
        private const uint SUB_CONTAINERS_AND_OBJECTS_INHERIT = 3;

        public static void GrantAdmins(string hklmPath)
        {
            EnablePrivilege("SeTakeOwnershipPrivilege");
            EnablePrivilege("SeRestorePrivilege");
            var name = @"MACHINE\" + hklmPath;
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var sid = new byte[admins.BinaryLength];
            admins.GetBinaryForm(sid, 0);
            var h = GCHandle.Alloc(sid, GCHandleType.Pinned);
            try
            {
                var psid = h.AddrOfPinnedObject();
                Check(SetNamedSecurityInfoW(name, SE_REGISTRY_KEY, OWNER_SECURITY_INFORMATION, psid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero), "take ownership");

                Check(GetNamedSecurityInfoW(name, SE_REGISTRY_KEY, DACL_SECURITY_INFORMATION, out _, out _, out var oldDacl, out _, out var sd), "read permissions");
                try
                {
                    var ea = new EXPLICIT_ACCESS
                    {
                        grfAccessPermissions = GENERIC_ALL,
                        grfAccessMode = GRANT_ACCESS,
                        grfInheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT,
                        Trustee = new TRUSTEE { TrusteeForm = TRUSTEE_IS_SID, TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP, ptstrName = psid },
                    };
                    Check(SetEntriesInAclW(1, ref ea, oldDacl, out var newDacl), "build permissions");
                    try { Check(SetNamedSecurityInfoW(name, SE_REGISTRY_KEY, DACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, newDacl, IntPtr.Zero), "set permissions"); }
                    finally { LocalFree(newDacl); }
                }
                finally { LocalFree(sd); }
            }
            finally { h.Free(); }
        }

        private static void Check(int err, string what)
        {
            if (err != 0) throw new InvalidOperationException($"Windows wouldn't let us {what} (error {err}).");
        }

        private static void EnablePrivilege(string privilege)
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0028 /* ADJUST_PRIVILEGES | QUERY */, out var token)) return;
            try
            {
                if (!LookupPrivilegeValueW(null, privilege, out var luid)) return;
                var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 2 /* SE_PRIVILEGE_ENABLED */ };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(token); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TRUSTEE
        {
            public IntPtr pMultipleTrustee;
            public int MultipleTrusteeOperation;
            public int TrusteeForm;
            public int TrusteeType;
            public IntPtr ptstrName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EXPLICIT_ACCESS
        {
            public uint grfAccessPermissions;
            public int grfAccessMode;
            public uint grfInheritance;
            public TRUSTEE Trustee;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetNamedSecurityInfoW(string name, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetNamedSecurityInfoW(string name, int type, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetEntriesInAclW(uint count, ref EXPLICIT_ACCESS entries, IntPtr oldAcl, out IntPtr newAcl);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, uint len, IntPtr prev, IntPtr retLen);

        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr h);
    }
}
