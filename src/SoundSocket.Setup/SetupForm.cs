using System.Diagnostics;
using System.Reflection;

namespace SoundSocket.Setup;

/// <summary>The installer window. Built in code (no designer files) so it's easy to read.</summary>
internal sealed class SetupForm : Form
{
    private static readonly Color HeaderBack = Color.FromArgb(0x1b, 0x22, 0x30);
    private static readonly Color HeaderSub = Color.FromArgb(0xa0, 0xae, 0xc0);
    private static readonly Color Muted = Color.FromArgb(0x6b, 0x72, 0x80);

    private readonly Label _status;
    private readonly CheckBox _desktop, _autostart, _launch, _vbcable;
    private string? _vbMessage;
    private readonly ProgressBar _progress;
    private readonly Label _progressText;
    private readonly Button _main, _cancel;
    private readonly LinkLabel _uninstall;
    private bool _done, _busy;

    public SetupForm()
    {
        Text = "SoundSocket Setup";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(560, 470);
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

        // ----- Header -----
        var header = new Panel { Dock = DockStyle.Top, Height = 112, BackColor = HeaderBack };
        var logo = new PictureBox { Size = new Size(64, 64), Location = new Point(24, 24), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.png"))
            if (s != null) logo.Image = Image.FromStream(s);
        var title = new Label { Text = "SoundSocket", ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 20f), AutoSize = true, Location = new Point(102, 22), BackColor = Color.Transparent };
        var sub = new Label { Text = $"Send any audio anywhere on your PC  ·  version {Installer.Version}", ForeColor = HeaderSub, AutoSize = true, Location = new Point(105, 66), BackColor = Color.Transparent };
        header.Controls.AddRange([logo, title, sub]);

        // ----- Body -----
        var body = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(26, 18, 26, 0),
            AutoScroll = false,
        };

        var installed = Installer.InstalledVersion;
        _status = new Label { AutoSize = true, MaximumSize = new Size(500, 0), Margin = new Padding(0, 0, 0, 12) };
        _status.Text = installed == null
            ? "Ready to install SoundSocket."
            : installed == Installer.Version
                ? $"SoundSocket {installed} is already installed. You can reinstall it."
                : $"SoundSocket {installed} is installed. This will update it to {Installer.Version}.\nYour settings are kept.";

        _desktop = new CheckBox { Text = "Add a shortcut to my desktop", AutoSize = true, Checked = installed == null || Installer.DesktopShortcutExists };
        _autostart = new CheckBox { Text = "Start SoundSocket when I log in to Windows", AutoSize = true, Checked = Installer.StartsWithWindows };
        _launch = new CheckBox { Text = "Open SoundSocket when setup is done", AutoSize = true, Checked = true };

        // VB-Cable: a virtual mic, so Discord can pick "CABLE Output" and hear SoundSocket.
        bool vbHere = Installer.VbCableInstalled;
        _vbcable = new CheckBox
        {
            Text = vbHere ? "VB-Cable is already installed ✓" : "Also install VB-Cable (a virtual mic for Discord)",
            AutoSize = true,
            Checked = !vbHere,
            Enabled = !vbHere,
            Visible = Installer.HasVbCable || vbHere,
        };
        var vbCredit = new LinkLabel
        {
            Text = "VB-Cable is made by VB-Audio. " + Installer.VbCableCredit,
            AutoSize = true, MaximumSize = new Size(500, 0), Font = new Font("Segoe UI", 8.5f),
            Margin = new Padding(20, 0, 0, 0), Visible = _vbcable.Visible,
        };
        vbCredit.Links.Add(vbCredit.Text.IndexOf("vb-cable.com", StringComparison.Ordinal), "vb-cable.com".Length, "https://vb-cable.com");
        vbCredit.LinkClicked += (_, e) => { try { Process.Start(new ProcessStartInfo((string)e.Link!.LinkData!) { UseShellExecute = true }); } catch { } };
        var where = new Label
        {
            Text = $"Installs to {Installer.InstallDir}\n(just for you, no admin needed)",
            ForeColor = Muted, AutoSize = true, MaximumSize = new Size(500, 0), Font = new Font("Segoe UI", 8.5f),
            Margin = new Padding(0, 12, 0, 0),
        };
        _progress = new ProgressBar { Width = 506, Height = 18, Visible = false, Margin = new Padding(0, 10, 0, 4) };
        _progressText = new Label { AutoSize = true, ForeColor = Muted, Visible = false, Font = new Font("Segoe UI", 8.5f) };
        body.Controls.AddRange([_status, _desktop, _autostart, _launch, _vbcable, vbCredit, where, _progress, _progressText]);

        // ----- Buttons -----
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 58, BackColor = Color.FromArgb(0xf3, 0xf4, 0xf6) };
        _main = new Button { Text = installed == null ? "Install" : installed == Installer.Version ? "Reinstall" : "Update", Size = new Size(110, 34), Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
        _cancel = new Button { Text = "Cancel", Size = new Size(96, 34), Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
        _main.Location = new Point(footer.Width - 124, 12);
        _cancel.Location = new Point(footer.Width - 228, 12);
        footer.Resize += (_, _) => { _main.Left = footer.ClientSize.Width - 124; _cancel.Left = footer.ClientSize.Width - 228; };
        _uninstall = new LinkLabel { Text = "Uninstall", AutoSize = true, Location = new Point(24, 20), Visible = installed != null };
        footer.Controls.AddRange([_main, _cancel, _uninstall]);

        Controls.Add(body);
        Controls.Add(footer);
        Controls.Add(header);
        AcceptButton = _main;
        CancelButton = _cancel;

        _main.Click += async (_, _) => await OnMainClick();
        _cancel.Click += (_, _) => Close();
        _uninstall.LinkClicked += (_, _) => OnUninstall();
        FormClosing += (_, e) => { if (_busy) e.Cancel = true; };

        if (!Installer.HasPayload)
        {
            _status.Text = "This setup file is missing SoundSocket's files.\nPlease download SoundSocket-Setup.exe again from the GitHub releases page.";
            _main.Enabled = false;
        }
    }

    private async Task OnMainClick()
    {
        if (_done)
        {
            if (_launch.Checked)
            {
                try { Installer.Launch(); }
                catch (Exception e) { MessageBox.Show(this, $"Couldn't open SoundSocket: {e.Message}", Text); }
            }
            Close();
            return;
        }

        _busy = true;
        _main.Enabled = _cancel.Enabled = _desktop.Enabled = _autostart.Enabled = false;
        _uninstall.Visible = false;
        _progress.Visible = _progressText.Visible = true;

        var opts = new InstallOptions(_desktop.Checked, _autostart.Checked, _vbcable.Enabled && _vbcable.Checked && Installer.HasVbCable);
        _vbcable.Enabled = false;
        var progress = new Progress<(int Percent, string Text)>(p =>
        {
            _progress.Value = Math.Clamp(p.Percent, 0, 100);
            _progressText.Text = p.Text;
        });

        try
        {
            await Task.Run(() => Installer.Install(opts, progress));
            if (opts.VbCable)
            {
                _progressText.Text = "Installing VB-Cable… approve the admin prompt.";
                _vbMessage = await Task.Run(Installer.InstallVbCable);
            }
            _done = true;
            _status.Text = "SoundSocket is installed! 🎉\nYou can find it in the Start menu."
                + (_vbMessage != null ? "\n\n" + _vbMessage : "");

            // VB-Cable needs a restart: ask now.
            if (opts.VbCable && _vbMessage != null && !_vbMessage.Contains("skipped"))
            {
                var answer = MessageBox.Show(this,
                    "VB-Cable needs your PC to restart before Discord can use it.\n\nRestart now?\n(Save anything you're working on first.)",
                    "Restart to finish", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (answer == DialogResult.Yes)
                {
                    Installer.RestartPc();
                    _launch.Checked = false; // no point opening it now
                    _status.Text = "Restarting in 10 seconds… SoundSocket will be ready after.";
                }
                else
                {
                    _status.Text += "\n\nRemember to restart later. SoundSocket will remind you.";
                }
            }
            _main.Text = "Finish";
            _main.Enabled = true;
            _main.Focus();
        }
        catch (Exception e)
        {
            _status.Text = "Setup couldn't finish.";
            _progressText.Text = e.Message;
            _progressText.ForeColor = Color.Firebrick;
            _main.Text = "Try again";
            _main.Enabled = _cancel.Enabled = _desktop.Enabled = _autostart.Enabled = true;
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnUninstall()
    {
        if (!File.Exists(Installer.UninstallerExe))
        {
            MessageBox.Show(this, "Couldn't find the uninstaller. Use Windows Settings → Apps instead.", Text);
            return;
        }
        Process.Start(new ProcessStartInfo(Installer.UninstallerExe, "--uninstall") { UseShellExecute = false });
        Close();
    }
}
