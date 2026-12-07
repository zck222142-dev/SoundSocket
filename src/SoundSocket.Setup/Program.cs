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
