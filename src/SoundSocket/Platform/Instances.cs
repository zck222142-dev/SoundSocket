using System.Diagnostics;

namespace SoundSocket.Platform;

/// <summary>Finds and closes other copies of SoundSocket (old versions left running after an update).</summary>
public static class Instances
{
    public static void CloseOthers()
    {
        var self = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("SoundSocket"))
        {
            try
            {
                if (p.Id == self) continue;
                if (IsHelper(p)) continue; // the short-lived admin helper that installs the mic plug-in
                Log.Info($"Closing old SoundSocket (process {p.Id}).");
                p.Kill();
                p.WaitForExit(5000);
            }
            catch (Exception e) { Log.Warn($"Couldn't close process {p.Id}: {e.Message}"); }
            finally { p.Dispose(); }
        }
    }

    /// <summary>Elevated helpers run as admin; we can't open them, and they end by themselves.</summary>
    private static bool IsHelper(Process p)
    {
        try { _ = p.StartTime; return false; }
        catch { return true; }
    }
}
