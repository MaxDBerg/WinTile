namespace WinTile.Ui;

/// <summary>First launch of a downloaded WinTile.exe: install it, or just run it.</summary>
sealed class WelcomeForm : Form
{
    public enum Choice { None, Install, RunOnly }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Choice Result { get; private set; }
    public bool Autostart => auto.Checked;
    readonly CheckBox auto;

    public WelcomeForm()
    {
        bool update = Installer.IsInstalled && Installer.InstalledVersion is Version iv && Installer.CurrentVersion > iv;

        Text = "WinTile";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Theme.Apply(this);

        // The margin lives on the panel: a Form's own Padding only moves docked controls,
        // and this panel isn't docked, so it sat flush against the left edge.
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false,
                                         Padding = new Padding(32, 26, 32, 24) };
        flow.Controls.Add(Theme.Label(update ? "Update WinTile" : "Welcome to WinTile", new Font("Segoe UI Semibold", 22f)));
        flow.Controls.Add(Theme.Label(update
                ? $"You have {Installer.InstalledVersion!.ToString(3)} installed. This is {Installer.CurrentVersion.ToString(3)}. Your settings and layout stay as they are."
                : "Your windows tile themselves: side by side, no overlap, no gaps to fiddle with. " +
                  "Ten workspaces, and WinTile remembers which app lives on which one.",
            Theme.Body, Theme.Dim, top: 4, bottom: 16, maxWidth: 520));

        if (!update)
        {
            flow.Controls.Add(Theme.Label("The keys you need", Theme.H2, bottom: 6));
            var keys = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 8) };
            keys.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
            keys.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foreach (var (k, d) in new[]
            {
                ("Win + 1 … 0", "go to workspace 1 … 10"),
                ("Win + Shift + 1 … 0", "send the window to that workspace"),
                ("Win + arrows", "focus the window in that direction"),
                ("Win + Shift + arrows", "swap windows"),
                ("Win + Ctrl + arrows", "make the window bigger / smaller"),
                ("Win + V", "float / tile this window"),
                ("Win + F", "fullscreen"),
                ("Win + W", "close the window"),
                ("Win + Shift + P", "pause WinTile"),
            })
            {
                keys.Controls.Add(Theme.Label(k, Theme.Mono, Theme.Accent, top: 3));
                keys.Controls.Add(Theme.Label(d, Theme.Body, Theme.Text, top: 3));
            }
            flow.Controls.Add(keys);
            flow.Controls.Add(Theme.Label("Hovering a window focuses it. Everything else is in Settings (tray icon → double-click).",
                Theme.Small, Theme.Dim, bottom: 10, maxWidth: 520));
        }

        auto = Theme.Check("Start WinTile when I sign in to Windows", update ? Installer.IsAutostart : true);
        flow.Controls.Add(auto);

        var install = Theme.Button(update ? "Update" : "Install", true);
        install.Click += (_, _) => { Result = Choice.Install; Close(); };
        var run = Theme.Button(update ? "Not now" : "Just run it");
        run.Click += (_, _) => { Result = update ? Choice.None : Choice.RunOnly; Close(); };
        var buttons = Theme.Row(install, run);
        buttons.Margin = new Padding(0, 20, 0, 0);
        flow.Controls.Add(buttons);
        if (!update)
            flow.Controls.Add(Theme.Label("Install puts WinTile in your Start menu (no admin needed). Uninstall any time from Windows Settings → Apps.",
                Theme.Small, Theme.Dim, top: 10, maxWidth: 520));

        Controls.Add(flow);
        AcceptButton = install;
    }
}
