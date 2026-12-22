using System.Diagnostics;

namespace WinTile.Ui;

/// <summary>Settings window. Edits a copy of the config; Save writes config.json and applies it live.</summary>
sealed class SettingsForm : Form
{
    readonly Config cfg;
    readonly Tiler tiler;
    readonly Action<Config> onSave;
    readonly Action<Action<uint, uint>> recordKey;
    readonly Action cancelRecord;

    readonly Panel content = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    readonly FlowLayoutPanel nav = new()
    {
        Dock = DockStyle.Left, Width = 190, FlowDirection = FlowDirection.TopDown, WrapContents = false,
        BackColor = Theme.Side, Padding = new Padding(10, 16, 10, 10),
    };
    readonly Dictionary<string, Control> pages = new();
    readonly Dictionary<string, Button> navButtons = new();
    readonly List<Action> commits = new(); // copy control values into cfg on save

    bool autostart = Installer.IsAutostart;

    public SettingsForm(Config current, Tiler tiler, Action<Config> onSave,
                        Action<Action<uint, uint>> recordKey, Action cancelRecord, string page = "General")
    {
        cfg = current.Clone();
        this.tiler = tiler;
        this.onSave = onSave;
        this.recordKey = recordKey;
        this.cancelRecord = cancelRecord;

        Text = "WinTile settings";
        TopMost = true; // floats above tiles like every floating window (see Tiler.SyncTopmost)
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(900, 620);
        MinimumSize = new Size(760, 520);
        Theme.Apply(this);

        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 58, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(16, 12, 8, 12), BackColor = Theme.Side,
        };
        var save = Theme.Button("Save", true);
        var cancel = Theme.Button("Cancel");
        save.Click += (_, _) => { if (Commit()) Close(); };
        cancel.Click += (_, _) => Close();
        bottom.Controls.Add(save);
        bottom.Controls.Add(cancel);
        var hint = Theme.Label("Changes apply as soon as you press Save.", Theme.Small, Theme.Dim, top: 7);
        bottom.Controls.Add(hint);
        AcceptButton = null; CancelButton = cancel;

        Controls.Add(content);
        Controls.Add(bottom);
        Controls.Add(nav);

        var logo = Theme.Label("WinTile", Theme.H2, Theme.Accent, bottom: 14);
        logo.Margin = new Padding(8, 0, 0, 14);
        nav.Controls.Add(logo);

        AddPage("General", GeneralPage());
        AddPage("Look", LookPage());
        AddPage("Keys", KeysPage());
        AddPage("Apps", AppsPage());
        AddPage("Memory", MemoryPage());
        AddPage("About", AboutPage());
        ShowPage(pages.ContainsKey(page) ? page : "General");

        FormClosed += (_, _) => cancelRecord();
    }

    // =====================================================================
    // frame
    // =====================================================================

    void AddPage(string name, Control page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        Theme.DarkScrollbars(page);
        content.Controls.Add(page);
        pages[name] = page;
        var b = new Button
        {
            Text = name, Width = 168, Height = 36, TextAlign = ContentAlignment.MiddleLeft,
            FlatStyle = FlatStyle.Flat, ForeColor = Theme.Text, BackColor = Theme.Side,
            Padding = new Padding(8, 0, 0, 0), Margin = new Padding(0, 0, 0, 2), Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(34, 34, 40);
        b.Click += (_, _) => ShowPage(name);
        nav.Controls.Add(b);
        navButtons[name] = b;
    }

    public void ShowPage(string name)
    {
        foreach (var (n, p) in pages) p.Visible = n == name;
        foreach (var (n, b) in navButtons)
        {
            b.BackColor = n == name ? Color.FromArgb(38, 38, 46) : Theme.Side;
            b.ForeColor = n == name ? Theme.Accent : Theme.Text;
        }
    }

    static FlowLayoutPanel Page(string title, string subtitle)
    {
        var p = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(28, 22, 28, 22), BackColor = Theme.Bg,
        };
        p.Controls.Add(Theme.Label(title, Theme.H1));
        p.Controls.Add(Theme.Label(subtitle, Theme.Body, Theme.Dim, top: 2, bottom: 8, maxWidth: 620));
        return p;
    }

    static void Section(Control page, string title, string? help = null)
    {
        page.Controls.Add(Theme.Label(title, Theme.H2, top: 18));
        if (help != null) page.Controls.Add(Theme.Label(help, Theme.Small, Theme.Dim, top: 2, maxWidth: 620));
    }

    CheckBox Check(Control page, string text, bool value, Action<bool> set, string? help = null)
    {
        var c = Theme.Check(text, value);
        page.Controls.Add(c);
        if (help != null)
        {
            var l = Theme.Label(help, Theme.Small, Theme.Dim, maxWidth: 600);
            l.Margin = new Padding(20, 0, 0, 0);
            page.Controls.Add(l);
        }
        commits.Add(() => set(c.Checked));
        return c;
    }

    NumericUpDown Number(Control page, string text, decimal value, decimal min, decimal max, Action<decimal> set, string unit = "")
    {
        var n = Theme.Number(value, min, max);
        var l = Theme.Label(text, top: 4); l.Width = 200; l.AutoSize = false; l.Height = 24;
        page.Controls.Add(Theme.Row(l, n, Theme.Label(unit, Theme.Small, Theme.Dim, top: 6)));
        commits.Add(() => set(n.Value));
        return n;
    }

    // =====================================================================
    // pages
    // =====================================================================

    Control GeneralPage()
    {
        var p = Page("General", "How WinTile behaves.");

        Section(p, "Startup");
        var auto = Theme.Check("Start WinTile when I sign in to Windows", autostart);
        auto.CheckedChanged += (_, _) => autostart = auto.Checked;
        p.Controls.Add(auto);
        Check(p, "Reopen my apps from last time", cfg.ReopenApps, v => cfg.ReopenApps = v,
            "At sign-in, apps that were open when you shut down start again and go back to their workspace.");
        Check(p, "Tell me when a new version is out", cfg.CheckForUpdates, v => cfg.CheckForUpdates = v,
            "Looks at WinTile's GitHub releases once a day. Nothing is downloaded or installed by itself.");

        Section(p, "Focus");
        Check(p, "Focus follows the mouse", cfg.FocusFollowsMouse, v => cfg.FocusFollowsMouse = v,
            "Hovering a window focuses it. Popups (Windows Hello, dialogs) keep focus until you're done.");
        Check(p, "Move the mouse to the window I focus with the keyboard", cfg.WarpCursor, v => cfg.WarpCursor = v);

        Section(p, "Workspaces");
        Number(p, "Number of workspaces", cfg.Workspaces, 1, 20, v => cfg.Workspaces = (int)v);
        Check(p, "Follow a window when I move it to another workspace", cfg.FollowWindowOnMove, v => cfg.FollowWindowOnMove = v);
        Check(p, "Taskbar only shows apps on the current workspace", cfg.TaskbarPerWorkspace, v => cfg.TaskbarPerWorkspace = v);
        return p;
    }

    Control LookPage()
    {
        var p = Page("Look", "Gaps, borders and the workspace indicator.");

        Section(p, "Gaps");
        Number(p, "Between windows", cfg.GapsInner, 0, 60, v => cfg.GapsInner = (int)v, "px");
        Number(p, "Around the screen edge", cfg.GapsOuter, 0, 100, v => cfg.GapsOuter = (int)v, "px");

        Section(p, "Window borders", "Windows 11 draws these; WinTile only picks the colour.");
        p.Controls.Add(ColorRow("Focused window", cfg.ActiveBorder, false, v => cfg.ActiveBorder = v));
        p.Controls.Add(ColorRow("Other windows", cfg.InactiveBorder, true, v => cfg.InactiveBorder = v));

        Section(p, "Workspace indicator", "The numbered pills inside the taskbar. Click one to go to that workspace.");
        Check(p, "Show it", cfg.Bar, v => cfg.Bar = v);
        var icons = new RadioButton { Text = "Next to the app icons", AutoSize = true, Checked = cfg.BarPosition != "left", Margin = new Padding(0, 4, 16, 0) };
        var left = new RadioButton { Text = "Left edge of the taskbar", AutoSize = true, Checked = cfg.BarPosition == "left", Margin = new Padding(0, 4, 0, 0) };
        var pl = Theme.Label("Position", top: 4); pl.AutoSize = false; pl.Width = 200; pl.Height = 24;
        p.Controls.Add(Theme.Row(pl, icons, left));
        commits.Add(() => cfg.BarPosition = left.Checked ? "left" : "icons");
        Number(p, "Offset", cfg.BarOffset, 0, 400, v => cfg.BarOffset = (int)v, "px");
        return p;
    }

    Control ColorRow(string text, string value, bool allowDefault, Action<string> set)
    {
        string current = value;
        var l = Theme.Label(text, top: 4); l.AutoSize = false; l.Width = 200; l.Height = 24;
        var swatch = new Panel { Width = 26, Height = 26, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 0, 8, 0) };
        var name = Theme.Label("", Theme.Mono, Theme.Dim, top: 4); name.Width = 90;
        var pick = Theme.Button("Pick…");
        var def = Theme.Button("Windows default");
        void Show()
        {
            var c = TryColor(current);
            swatch.BackColor = c ?? Theme.Field;
            name.Text = c == null ? "default" : current;
        }
        pick.Click += (_, _) =>
        {
            using var d = new ColorDialog { FullOpen = true, Color = TryColor(current) ?? Theme.Accent };
            if (d.ShowDialog(this) == DialogResult.OK) { current = $"#{d.Color.R:x2}{d.Color.G:x2}{d.Color.B:x2}"; Show(); }
        };
        def.Click += (_, _) => { current = "default"; Show(); };
        Show();
        commits.Add(() => set(current));
        var row = Theme.Row(l, swatch, name, pick);
        if (allowDefault) row.Controls.Add(def);
        return row;
    }

    static Color? TryColor(string s)
    {
        s = s.TrimStart('#');
        if (s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v))
            return Color.FromArgb((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF);
        return null;
    }

    // ---------------- keys ----------------

    Control KeysPage()
    {
        var p = Page("Keys", "Select a row and press Record to change its keys. Win-key shortcuts don't open the Start menu.");
        var grid = new DataGridView { Width = 620, Height = 360, AllowUserToAddRows = false, Margin = new Padding(0, 10, 0, 0) };
        Theme.Grid(grid);
        var keyCol = new DataGridViewTextBoxColumn { HeaderText = "Keys", FillWeight = 40, ReadOnly = true };
        var actCol = new DataGridViewComboBoxColumn
        {
            HeaderText = "Does", FillWeight = 60, FlatStyle = FlatStyle.Flat,
            DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing,
        };
        var actions = Config.KnownActions();
        foreach (var a in cfg.Binds.Values) if (!actions.Contains(a)) actions.Add(a); // e.g. "exec wt.exe"
        actCol.Items.AddRange(actions.Cast<object>().ToArray());
        grid.Columns.Add(keyCol);
        grid.Columns.Add(actCol);

        void Fill(Dictionary<string, string> binds)
        {
            grid.Rows.Clear();
            foreach (var (k, a) in binds.OrderBy(b => Order(b.Value)).ThenBy(b => Num(b.Value)).ThenBy(b => b.Value).ThenBy(b => b.Key))
            {
                if (!actCol.Items.Contains(a)) actCol.Items.Add(a);
                grid.Rows.Add(k, a);
            }
        }
        Fill(cfg.Binds);

        var status = Theme.Label("", Theme.Small, Theme.Accent, top: 6);
        var record = Theme.Button("Record keys", true);
        var add = Theme.Button("Add");
        var remove = Theme.Button("Remove");
        var program = Theme.Button("Add app launcher…");
        var reset = Theme.Button("Reset to defaults");

        void Record(DataGridViewRow row)
        {
            status.Text = "Press the new key combination now (Esc cancels)…";
            recordKey((vk, mods) =>
            {
                if (IsDisposed) return;
                if (mods == 0 && vk == 0x1B) { status.Text = "Cancelled."; return; }
                if (mods == 0) { status.Text = "Use at least one of Win / Ctrl / Alt. Try again…"; Record(row); return; }
                var combo = Config.ComboString(vk, mods);
                if (Config.VkName(vk).Length == 0) { status.Text = "That key isn't supported, try another…"; Record(row); return; }
                foreach (DataGridViewRow r in grid.Rows)
                    if (r != row && string.Equals(r.Cells[0].Value as string, combo, StringComparison.OrdinalIgnoreCase))
                    {
                        status.Text = $"{combo} was used for \"{r.Cells[1].Value}\" — that one is now unassigned.";
                        r.Cells[0].Value = "";
                        row.Cells[0].Value = combo;
                        return;
                    }
                row.Cells[0].Value = combo;
                status.Text = $"Set to {combo}.";
            });
        }
        record.Click += (_, _) => { if (grid.CurrentRow != null) Record(grid.CurrentRow); };
        grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && e.ColumnIndex == 0) Record(grid.Rows[e.RowIndex]); };
        add.Click += (_, _) =>
        {
            int i = grid.Rows.Add("", "focus left");
            grid.CurrentCell = grid.Rows[i].Cells[0];
            Record(grid.Rows[i]);
        };
        remove.Click += (_, _) => { if (grid.CurrentRow != null) grid.Rows.Remove(grid.CurrentRow); };
        program.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "Programs|*.exe;*.lnk;*.bat;*.cmd|All files|*.*", Title = "App to open with a shortcut" };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            var action = $"exec \"{d.FileName}\"";
            actCol.Items.Add(action);
            int i = grid.Rows.Add("", action);
            grid.CurrentCell = grid.Rows[i].Cells[0];
            Record(grid.Rows[i]);
        };
        reset.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Replace all shortcuts with the defaults?", "WinTile", MessageBoxButtons.YesNo) == DialogResult.Yes)
                Fill(Config.DefaultBinds());
        };

        p.Controls.Add(grid);
        p.Controls.Add(Theme.Row(record, add, program, remove, reset));
        p.Controls.Add(status);

        commits.Add(() =>
        {
            var b = new Dictionary<string, string>();
            foreach (DataGridViewRow r in grid.Rows)
                if (r.Cells[0].Value is string k && k.Length > 0 && r.Cells[1].Value is string a && a.Length > 0)
                    b[k] = a;
            cfg.Binds = b;
        });
        return p;
    }

    static int Num(string action) => int.TryParse(action.Split(' ').Last(), out int n) ? n : 0;

    static int Order(string action)
    {
        var verb = action.Split(' ')[0];
        return verb switch
        {
            "workspace" => 0, "movetoworkspace" => 1, "focus" => 2, "move" => 3, "resize" => 4,
            "exec" => 6, "settings" or "reload" or "pause" or "quit" or "startup" => 7, _ => 5,
        };
    }

    // ---------------- apps ----------------

    Control AppsPage()
    {
        var p = Page("Apps", "Special treatment for particular apps. WinTile handles most apps fine without anything here.");
        AppList(p, "Games", "Never tiled. When you switch away the game goes behind your other windows, and is minimized " +
                            "only after the delay below, so quick switching can't upset it. " +
                            "Full-screen games are detected by themselves; add one here if it isn't.", cfg.GameProcesses);
        Number(p, "Minimize games after", cfg.GameMinimizeAfter, -1, 600, v => cfg.GameMinimizeAfter = (int)v,
            "seconds away   (0 = right away, -1 = never)");
        AppList(p, "Always floating", "Opened as a normal free window on top instead of a tile.", cfg.FloatProcesses);
        AppList(p, "Ignored", "WinTile leaves these alone completely.", cfg.IgnoreProcesses);
        return p;
    }

    void AppList(Control page, string title, string help, List<string> target)
    {
        Section(page, title, help);
        var list = Theme.List(target);
        list.Margin = new Padding(0, 8, 0, 0);
        var add = Theme.Button("Add…");
        var remove = Theme.Button("Remove");
        add.Click += (_, _) =>
        {
            var name = PickApp(title);
            if (name != null && !list.Items.Cast<string>().Contains(name, StringComparer.OrdinalIgnoreCase)) list.Items.Add(name);
        };
        remove.Click += (_, _) => { if (list.SelectedIndex >= 0) list.Items.RemoveAt(list.SelectedIndex); };
        page.Controls.Add(list);
        page.Controls.Add(Theme.Row(add, remove));
        commits.Add(() => { target.Clear(); target.AddRange(list.Items.Cast<string>()); });
    }

    /// <summary>Pick an open app, browse for an exe, or type a name.</summary>
    string? PickApp(string title)
    {
        using var f = new Form
        {
            Text = $"Add to {title}", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        Theme.Apply(f);
        var combo = new ComboBox { Width = 320, DropDownStyle = ComboBoxStyle.DropDown, FlatStyle = FlatStyle.Flat, BackColor = Theme.Field, ForeColor = Theme.Text };
        combo.Items.AddRange(tiler.OpenApps().Cast<object>().ToArray());
        var browse = Theme.Button("Browse…");
        browse.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "Programs|*.exe" };
            if (d.ShowDialog(f) == DialogResult.OK) combo.Text = Path.GetFileName(d.FileName);
        };
        var ok = Theme.Button("Add", true); ok.DialogResult = DialogResult.OK;
        var cancel = Theme.Button("Cancel"); cancel.DialogResult = DialogResult.Cancel;
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(18) };
        flow.Controls.Add(Theme.Label("Pick an open app, or browse for its program file:", bottom: 6));
        flow.Controls.Add(Theme.Row(combo, browse));
        flow.Controls.Add(Theme.Row(ok, cancel));
        f.Controls.Add(flow);
        f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog(this) != DialogResult.OK) return null;
        var name = combo.Text.Trim();
        if (name.Length == 0) return null;
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
    }

    // ---------------- memory ----------------

    Control MemoryPage()
    {
        var p = Page("Memory",
            "WinTile remembers which workspace every app lives on, by itself. Move a window and it remembers the new place. " +
            "Nothing to set up.");
        var grid = new DataGridView { Width = 620, Height = 270, AllowUserToAddRows = false, ReadOnly = true, Margin = new Padding(0, 10, 0, 0) };
        Theme.Grid(grid);
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "App", FillWeight = 50 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Workspace", FillWeight = 20 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Reopens at sign-in", FillWeight = 30 });
        var overlap = Theme.Label("", Theme.Small, Theme.Text, top: 12, maxWidth: 620);
        var openList = Theme.Button("Open Windows startup apps");
        openList.Click += (_, _) => UpdateChecker.Open(Autostart.WindowsSettingsPage);
        var openRow = Theme.Row(openList);
        void Fill()
        {
            // only worth a hint if WinTile is there at sign-in to take over
            var twice = autostart ? tiler.OpenedTwice(Autostart.OtherApps()) : new List<string>();
            grid.Rows.Clear();
            foreach (var (app, ws, reopens) in tiler.RememberedApps())
                grid.Rows.Add(app, ws, twice.Contains(app) ? "yes, by Windows (slower)" : reopens ? "yes" : "—");
            overlap.Text = "Windows also opens " + string.Join(", ", twice.Select(Path.GetFileNameWithoutExtension)) +
                " at sign-in, so WinTile waits for Windows. Turn it off in Windows' startup apps and WinTile opens it sooner, " +
                "whenever it was open when you shut down.";
            overlap.Visible = openRow.Visible = twice.Count > 0;
        }
        Fill();
        var forget = Theme.Button("Forget selected");
        forget.Click += (_, _) =>
        {
            foreach (DataGridViewRow r in grid.SelectedRows) if (r.Cells[0].Value is string a) tiler.ForgetApp(a);
            Fill();
        };
        var refresh = Theme.Button("Refresh");
        refresh.Click += (_, _) => Fill();
        p.Controls.Add(grid);
        p.Controls.Add(Theme.Row(forget, refresh));
        p.Controls.Add(overlap);
        p.Controls.Add(openRow);
        p.Controls.Add(Theme.Label(
            "Forgetting an app that's open right now only lasts until you move it again. " +
            "Games, Windows' own apps and Store apps are remembered but never reopened automatically.",
            Theme.Small, Theme.Dim, top: 8, maxWidth: 620));
        return p;
    }

    // ---------------- about ----------------

    Control AboutPage()
    {
        var p = Page("About", $"WinTile {Installer.CurrentVersion.ToString(3)} — tiling window manager for Windows.");

        Section(p, "Installation");
        string where = Installer.IsInstalledCopy ? $"Installed in {Installer.Dir}"
                     : Installer.IsInstalled ? $"Running a separate copy from {Path.GetDirectoryName(Environment.ProcessPath)}. The installed one is in {Installer.Dir}."
                     : $"Running without installing, from {Path.GetDirectoryName(Environment.ProcessPath)}.";
        p.Controls.Add(Theme.Label(where, Theme.Small, Theme.Dim, top: 4, maxWidth: 620));
        var row = Theme.Row();
        if (!Installer.IsInstalledCopy)
        {
            var install = Theme.Button(Installer.IsInstalled ? "Install this version" : "Install", true);
            install.Click += (_, _) => RunSelf("--install");
            row.Controls.Add(install);
        }
        if (Installer.IsInstalled)
        {
            var un = Theme.Button("Uninstall…");
            un.Click += (_, _) => RunSelf("--uninstall", Installer.InstalledExe);
            row.Controls.Add(un);
        }
        p.Controls.Add(row);

        Section(p, "Files", "Everything WinTile stores is in one folder. Copy config.json to another PC to bring your settings along.");
        var cfgBtn = Theme.Button("Open config file");
        cfgBtn.Click += (_, _) => Shell("notepad.exe", $"\"{Config.FilePath}\"");
        var folder = Theme.Button("Open settings folder");
        folder.Click += (_, _) => Shell("explorer.exe", $"\"{Config.Dir}\"");
        p.Controls.Add(Theme.Row(cfgBtn, folder));
        p.Controls.Add(Theme.Label("config.json — settings     memory.json — which app is on which workspace     wintile.log — diagnostics",
            Theme.Small, Theme.Dim, top: 8, maxWidth: 620));

        Section(p, "Command line", "For scripts, Stream Deck, AutoHotkey…");
        p.Controls.Add(Theme.Label("WinTile.exe dispatch \"workspace 3\"\nWinTile.exe dispatch \"movetoworkspace 2\"\nWinTile.exe dispatch settings",
            Theme.Mono, Theme.Text, top: 6));
        return p;
    }

    static void RunSelf(string arg, string? exe = null)
    {
        try { Process.Start(new ProcessStartInfo(exe ?? Environment.ProcessPath!, arg) { UseShellExecute = false }); } catch { }
    }

    static void Shell(string file, string args)
    {
        try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true }); } catch { }
    }

    // =====================================================================
    // save
    // =====================================================================

    bool Commit()
    {
        cancelRecord();
        foreach (var c in commits) c();
        var errors = new List<string>();
        cfg.ParseBinds(errors);
        if (errors.Count > 0)
        {
            MessageBox.Show(this, string.Join("\n", errors), "WinTile — fix these shortcuts first", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            ShowPage("Keys");
            return false;
        }
        try
        {
            cfg.Save();
            if (autostart != Installer.IsAutostart || autostart)
                Installer.SetAutostart(autostart, Installer.IsInstalled ? Installer.InstalledExe : Environment.ProcessPath);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"Couldn't save: {e.Message}", "WinTile", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        onSave(cfg.Clone());
        return true;
    }
}
