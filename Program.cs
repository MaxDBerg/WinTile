using Microsoft.Win32;

namespace WinTile;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] is "dispatch" or "-d")
            return Ipc.Send(string.Join(' ', args.Skip(1))) ? 0 : 1;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (args.Length >= 2 && args[0] == "--snapshot") return Snapshot(args[1]); // dev: render the UI to PNGs
        if (args.Contains("--uninstall")) return Uninstall();
        if (args.Contains("--install")) return Install(Installer.IsAutostart || !Installer.IsInstalled) ? 0 : 1;

        bool atLogin = args.Contains("--startup");
        bool firstRun = args.Contains("--first-run");
        if (!atLogin && Installer.ShouldWelcome())
        {
            using var w = new Ui.WelcomeForm();
            Application.Run(w);
            switch (w.Result)
            {
                case Ui.WelcomeForm.Choice.Install:
                    return Install(w.Autostart) ? 0 : 1;
                case Ui.WelcomeForm.Choice.RunOnly:
                    Installer.MarkWelcomed();
                    if (w.Autostart) Installer.SetAutostart(true);
                    firstRun = true;
                    break;
                default:
                    if (!Ipc.IsRunning) return 0;
                    break; // "not now" on an update: fall through to opening settings of the running one
            }
        }

        using var mutex = new Mutex(true, @"Local\WinTile.SingleInstance", out bool created);
        if (!created)
        {
            // already running: launching it again opens settings
            if (!atLogin && !Ipc.Send("settings"))
                MessageBox.Show("WinTile is already running (check the tray).", "WinTile");
            return 0;
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        if (atLogin) WaitForTaskbar();
        Application.Run(new App(atLogin, firstRun));
        return 0;
    }

    /// <summary>The sign-in task can beat Explorer: the tray icon, the bar and the work area all need its taskbar.</summary>
    static void WaitForTaskbar()
    {
        long start = Environment.TickCount64;
        while (Environment.TickCount64 - start < 30_000)
        {
            var bar = Native.FindWindow("Shell_TrayWnd", null);
            if (bar != IntPtr.Zero && Native.IsWindowVisible(bar)) break;
            Thread.Sleep(50);
        }
        Log.Write($"sign-in: waited {Environment.TickCount64 - start} ms for the taskbar");
    }

    /// <summary>Copy to the install folder, then start the installed copy.</summary>
    static bool Install(bool autostart)
    {
        if (!Installer.Install(autostart, out var error))
        {
            MessageBox.Show($"Installing WinTile failed:\n{error}", "WinTile", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Installer.InstalledExe, "--first-run")
            { UseShellExecute = false, WorkingDirectory = Installer.Dir });
        }
        catch (Exception e) { Log.Write($"start after install failed: {e.Message}"); }
        return true;
    }

    static int Snapshot(string dir)
    {
        Directory.CreateDirectory(dir);
        void Save(Form f, string name)
        {
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-20000, -20000);
            f.ShowInTaskbar = false;
            f.Show();
            Application.DoEvents();
            using var bmp = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
            bmp.Save(Path.Combine(dir, name + ".png"));
        }
        using (var w = new Ui.WelcomeForm()) { Save(w, "welcome"); w.Close(); }
        var cfg = Config.Load(out _);
        var tiler = new Tiler(cfg);
        foreach (var page in new[] { "General", "Look", "Keys", "Apps", "Memory", "About" })
        {
            using var s = new Ui.SettingsForm(cfg, tiler, _ => { }, _ => { }, () => { }, page);
            Save(s, "settings-" + page);
            s.Close();
        }
        using (var c = new Ui.RestoreCard(() => new() { ("chrome", 2, true), ("Deck", 4, false), ("Discord", 2, true) })) { Save(c, "restore"); c.Close(); }
        return 0;
    }

    static int Uninstall()
    {
        using var f = new Form
        {
            Text = "Uninstall WinTile", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        Ui.Theme.Apply(f);
        var keep = Ui.Theme.Check("Also delete my settings and remembered layout", false);
        var yes = Ui.Theme.Button("Uninstall", true); yes.DialogResult = DialogResult.OK;
        var no = Ui.Theme.Button("Cancel"); no.DialogResult = DialogResult.Cancel;
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(24) };
        flow.Controls.Add(Ui.Theme.Label("Uninstall WinTile?", Ui.Theme.H1));
        flow.Controls.Add(Ui.Theme.Label("All windows are put back to normal first.", Ui.Theme.Body, Ui.Theme.Dim, top: 4));
        flow.Controls.Add(keep);
        var row = Ui.Theme.Row(yes, no); row.Margin = new Padding(0, 18, 0, 0);
        flow.Controls.Add(row);
        f.Controls.Add(flow);
        f.AcceptButton = yes; f.CancelButton = no;
        if (f.ShowDialog() != DialogResult.OK) return 1;
        Installer.Uninstall(keep.Checked);
        MessageBox.Show("WinTile has been uninstalled.", "WinTile");
        return 0;
    }
}

/// <summary>`WinTile.exe dispatch "workspace 2"` sends an action to the running instance.</summary>
sealed class Ipc : NativeWindow
{
    const string Title = "WinTile.IPC";
    const int WM_COPYDATA = 0x004A;
    readonly Action<string> onCommand;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr FindWindow(string? cls, string title);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref COPYDATASTRUCT l);

    public Ipc(Action<string> onCommand)
    {
        this.onCommand = onCommand;
        CreateHandle(new CreateParams { Caption = Title, Parent = new IntPtr(-3) /* HWND_MESSAGE */ });
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_COPYDATA)
        {
            var cds = System.Runtime.InteropServices.Marshal.PtrToStructure<COPYDATASTRUCT>(m.LParam);
            var text = System.Runtime.InteropServices.Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2);
            onCommand(text);
            m.Result = new IntPtr(1);
            return;
        }
        base.WndProc(ref m);
    }

    public static bool IsRunning => FindWindowMessageOnly() != IntPtr.Zero;

    public static bool Send(string command)
    {
        var h = FindWindowMessageOnly();
        if (h == IntPtr.Zero) { Console.Error.WriteLine("WinTile is not running"); return false; }
        var ptr = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(command);
        try
        {
            var cds = new COPYDATASTRUCT { dwData = IntPtr.Zero, cbData = command.Length * 2, lpData = ptr };
            SendMessage(h, WM_COPYDATA, IntPtr.Zero, ref cds);
            return true;
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string title);

    static IntPtr FindWindowMessageOnly() => FindWindowEx(new IntPtr(-3), IntPtr.Zero, null, Title);
}

sealed class App : ApplicationContext
{
    readonly SynchronizationContext ui;
    readonly Tiler tiler;
    readonly KeyboardHook kb;
    readonly NotifyIcon tray;
    readonly Ipc ipc;
    readonly BarManager bar;
    readonly UpdateChecker updates;
    readonly ToolStripMenuItem updateItem = new() { Visible = false };
    string updateUrl = UpdateChecker.ReleasesPage;
    readonly ToolStripMenuItem pauseItem, autostartItem;
    readonly System.Windows.Forms.Timer displayTimer = new() { Interval = 400 };
    readonly Icon appIcon = LoadAppIcon();
    Ui.SettingsForm? settings;
    bool paused, quitting;

    public App(bool atLogin, bool firstRun = false)
    {
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        ui = SynchronizationContext.Current!;

        var cfg = Config.Load(out var cfgError);
        tiler = new Tiler(cfg);
        tiler.AppCommand += OnAppCommand;

        kb = new KeyboardHook(action => ui.Post(_ => tiler.Run(action), null), a => ui.Post(_ => a(), null));
        var errors = new List<string>();
        kb.SetBinds(cfg.ParseBinds(errors));

        var menu = new ContextMenuStrip();
        var settingsItem = new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings());
        settingsItem.Font = new Font(settingsItem.Font, FontStyle.Bold);
        pauseItem = new ToolStripMenuItem("Pause tiling", null, (_, _) => TogglePause());
        autostartItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleAutostart()) { Checked = Installer.IsAutostart };
        updateItem.Click += (_, _) => UpdateChecker.Open(updateUrl);
        menu.Items.Add(updateItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(pauseItem);
        menu.Items.Add(autostartItem);
        menu.Items.Add(new ToolStripMenuItem("Reopen last session's apps", null, (_, _) => { tiler.ReopenLastSession(); tiler.RunStartupApps(); }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit (puts windows back)", null, (_, _) => Quit()));
        menu.Opening += (_, _) => autostartItem.Checked = Installer.IsAutostart;
        tray = new NotifyIcon { Icon = appIcon, Text = "WinTile", ContextMenuStrip = menu, Visible = true };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowSettings(); };
        tray.BalloonTipClicked += (_, _) => 
        {
            if (tray.BalloonTipTitle == UpdateTitle) UpdateChecker.Open(updateUrl);
            else if (tray.BalloonTipTitle == OverlapTitle) UpdateChecker.Open(Autostart.WindowsSettingsPage);
        };

        Application.ThreadException += (_, e) => Log.Write($"ui exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, _) => SafeStop();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeStop();
        SystemEvents.SessionEnding += (_, _) => SafeStop();
        SystemEvents.DisplaySettingsChanged += (_, _) => ui.Post(_ => KickDisplay(), null);
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General)
                ui.Post(_ => KickDisplay(), null);
        };
        displayTimer.Tick += (_, _) => { displayTimer.Stop(); tiler.OnDisplayChanged(); };

        tiler.Start(restoreSession: atLogin);
        kb.Start();
        ipc = new Ipc(cmd => { if (cmd.Trim() == "settings") ShowSettings(); else tiler.Run(cmd); });
        bar = new BarManager(tiler);
        bar.Start();
        updates = new UpdateChecker(() => tiler.Config.CheckForUpdates, OnUpdateFound);

        // keep the autostart path current, but never point it away from the installed copy
        if (Installer.IsAutostart && (Installer.IsInstalledCopy || !Installer.IsInstalled)) Installer.SetAutostart(true);
        if (atLogin)
        {
            // Windows reopening apps too (its own setting) can't be predicted: let it go first
            if (Autostart.WindowsRestartsApps) After(8000, BringBackApps);
            else BringBackApps();
        }

        errors.Insert(0, cfgError ?? "");
        var msg = string.Join("\n", errors.Where(e => e.Length > 0));
        if (msg.Length > 0) tray.ShowBalloonTip(5000, "WinTile config", msg, ToolTipIcon.Warning);
        else if (firstRun)
            tray.ShowBalloonTip(6000, "WinTile is running",
                "Your windows are tiled. Win + 1…0 switches workspace. Double-click this icon for settings.", ToolTipIcon.None);
    }

    static void After(int ms, Action action)
    {
        var t = new System.Windows.Forms.Timer { Interval = ms };
        t.Tick += (_, _) => { t.Dispose(); action(); };
        t.Start();
    }

    /// <summary>Signed in: reopen last session's apps, except those Windows starts itself (or they'd open twice).</summary>
    void BringBackApps()
    {
        if (paused || quitting) return;
        var windowsStarts = Autostart.OtherApps();
        tiler.ReopenLastSession(windowsStarts);
        tiler.RunStartupApps(windowsStarts);
        // Windows takes its time, up to a minute: start whatever still hasn't come after that
        var twice = tiler.OpenedTwice(windowsStarts);
        After(120_000, () =>
        {
            if (paused || quitting) return;
            tiler.StartMissingApps();
            HintOverlap(tiler.NotYetHinted(twice)); // now that things have calmed down
        });
        if (tiler.RestoreProgress().Any(a => !a.Done)) new Ui.RestoreCard(tiler.RestoreProgress).Show();
    }

    const string OverlapTitle = "Faster sign-in";

    /// <summary>Once per app: Windows opens it at sign-in, and WinTile would do it sooner.</summary>
    void HintOverlap(List<string> apps)
    {
        if (apps.Count == 0) return;
        var names = string.Join(", ", apps.Select(Path.GetFileNameWithoutExtension));
        Log.Write($"hint: also started by Windows: {names}");
        tray.ShowBalloonTip(15000, OverlapTitle,
            $"Windows also opens {names} at sign-in, which is slower. " +
            $"Click to turn {(apps.Count == 1 ? "it" : "them")} off there and let WinTile do it.", ToolTipIcon.Info);
    }

    const string UpdateTitle = "WinTile update";

    void OnUpdateFound(Version v, string url, bool announce)
    {
        updateUrl = url;
        updateItem.Text = $"WinTile {v.ToString(3)} is out: open the release page";
        updateItem.Visible = true;
        if (announce)
            tray.ShowBalloonTip(10000, UpdateTitle,
                $"WinTile {v.ToString(3)} is out (you have {Installer.CurrentVersion.ToString(3)}). Click to open the release page.",
                ToolTipIcon.Info);
    }

    void KickDisplay() { displayTimer.Stop(); displayTimer.Start(); }

    void OnAppCommand(string cmd)
    {
        switch (cmd)
        {
            case "reload": Reload(); break;
            case "pause": TogglePause(); break;
            case "quit": Quit(); break;
            case "settings": ShowSettings(); break;
        }
    }

    void ShowSettings(string page = "General")
    {
        if (settings is { IsDisposed: false })
        {
            if (settings.WindowState == FormWindowState.Minimized) settings.WindowState = FormWindowState.Normal;
            settings.ShowPage(page);
            Native.ForceForeground(settings.Handle);
            return;
        }
        settings = new Ui.SettingsForm(tiler.Config, tiler, ApplySettings, kb.RecordNext, kb.CancelRecord, page);
        settings.FormClosed += (_, _) => settings = null;
        settings.Show();
        Native.ForceForeground(settings.Handle);
    }

    void ApplySettings(Config cfg)
    {
        var errors = new List<string>();
        kb.SetBinds(cfg.ParseBinds(errors));
        tiler.Reload(cfg);
        bar.Sync();
        autostartItem.Checked = Installer.IsAutostart;
    }

    void Reload()
    {
        var cfg = Config.Load(out var err);
        var errors = new List<string>();
        kb.SetBinds(cfg.ParseBinds(errors));
        if (err != null) errors.Insert(0, err);
        tiler.Reload(cfg);
        bar.Sync();
        tray.ShowBalloonTip(1500, "WinTile", errors.Count > 0 ? string.Join("\n", errors) : "Config reloaded",
            errors.Count > 0 ? ToolTipIcon.Warning : ToolTipIcon.None);
    }

    void TogglePause()
    {
        paused = !paused;
        kb.Paused = paused;
        if (paused) tiler.Stop(); else tiler.Start();
        bar.SetEnabled(!paused);
        pauseItem.Checked = paused;
        tray.Icon = paused ? MakeIcon(true) : appIcon;
        tray.Text = paused ? "WinTile (paused)" : "WinTile";
    }

    void ToggleAutostart()
    {
        Installer.SetAutostart(!Installer.IsAutostart, Installer.IsInstalled ? Installer.InstalledExe : Environment.ProcessPath);
        autostartItem.Checked = Installer.IsAutostart;
    }

    void SafeStop()
    {
        try { tiler.Stop(); } catch { }
    }

    void Quit()
    {
        if (quitting) return;
        quitting = true;
        try { settings?.Close(); } catch { }
        kb.Dispose();
        try { bar.Dispose(); } catch { }
        updates.Dispose();
        SafeStop();
        tray.Visible = false;
        tray.Dispose();
        ExitThread();
    }

    static Icon LoadAppIcon()
    {
        try
        {
            using var s = typeof(App).Assembly.GetManifestResourceStream("wintile.ico");
            if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
        }
        catch { }
        return MakeIcon(false);
    }

    static Icon MakeIcon(bool paused)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            var c = paused ? Color.Gray : Color.FromArgb(0x33, 0xcc, 0xff);
            using var b = new SolidBrush(c);
            g.FillRectangle(b, 1, 1, 14, 30);
            g.FillRectangle(b, 17, 1, 14, 14);
            g.FillRectangle(b, 17, 17, 14, 14);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
