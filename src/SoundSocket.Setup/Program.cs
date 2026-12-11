namespace SoundSocket.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        bool uninstall = args.Contains("--uninstall")
            || Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").Equals("uninstall", StringComparison.OrdinalIgnoreCase);

        if (uninstall) return RunUninstall();

        // The 32-bit setup on a 64-bit PC: the normal version is better there (and has the same Simple view).
        if (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem
            && MessageBox.Show("This is the 32-bit version of SoundSocket, made for 32-bit Windows 10.\n\n"
                + "This PC is 64-bit, so the normal SoundSocket-Setup.exe is the better choice (it has the same Simple view, "
                + "plus the full board). The mic plug-in isn't available in the 32-bit version on a 64-bit PC.\n\n"
                + "Install the 32-bit version anyway?", "SoundSocket (32-bit)",
                MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return 0;

        Application.Run(new SetupForm());
        return 0;
    }

    private static int RunUninstall()
    {
        if (MessageBox.Show("Remove SoundSocket from this PC?", "Uninstall SoundSocket",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return 1;

        bool deleteSettings = MessageBox.Show(
            "Also delete your SoundSocket settings (your nodes, wires, effects and hotkeys)?\n\n" +
            "Choose No to keep them in case you install SoundSocket again. Your recordings are never deleted.",
            "Uninstall SoundSocket", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        try
        {
            Installer.Uninstall(deleteSettings);
            MessageBox.Show("SoundSocket was removed.", "Uninstall SoundSocket", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception e)
        {
            MessageBox.Show($"Something went wrong while removing SoundSocket:\n\n{e.Message}", "Uninstall SoundSocket",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }
}
