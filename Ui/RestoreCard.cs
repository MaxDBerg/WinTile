namespace WinTile.Ui;

/// <summary>
/// Small card in the corner while last session's apps come back after signing in.
/// Never takes focus; click it to dismiss it.
/// </summary>
sealed class RestoreCard : Form
{
    const int MaxSeconds = 90;
    readonly Func<List<(string App, int Workspace, bool Done)>> progress;
    readonly TableLayoutPanel rows = new() { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 8, 0, 0) };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
    readonly long started = Environment.TickCount64;
    long doneAt;
    string shown = "";

    public RestoreCard(Func<List<(string App, int Workspace, bool Done)>> progress)
    {
        this.progress = progress;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Theme.Apply(this);
        BackColor = Theme.Side;

        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false,
                                         Padding = new Padding(18, 14, 18, 14) };
        flow.Controls.Add(Theme.Label("Bringing back your apps", Theme.H2));
        flow.Controls.Add(rows);
        Controls.Add(flow);

        UpdateRows();
        timer.Tick += (_, _) => Tick();
        timer.Start();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= (int)(Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST);
            return p;
        }
    }

    void Tick()
    {
        bool allDone = UpdateRows();
        long now = Environment.TickCount64;
        if (allDone && doneAt == 0) doneAt = now;
        if ((doneAt != 0 && now - doneAt > 2000) || now - started > MaxSeconds * 1000L) Close();
    }

    /// <summary>True when every app is back.</summary>
    bool UpdateRows()
    {
        var items = progress();
        var key = string.Join("|", items);
        if (key != shown)
        {
            shown = key;
            SuspendLayout();
            foreach (var c in rows.Controls.Cast<Control>().ToList()) c.Dispose();
            foreach (var (app, ws, done) in items)
            {
                var name = Theme.Label(app, Theme.Body, done ? Theme.Text : Theme.Dim, top: 3);
                name.Margin = new Padding(0, 3, 28, 0);
                rows.Controls.Add(name);
                rows.Controls.Add(Theme.Label(done ? $"on workspace {ws}" : "opening…", Theme.Body, done ? Theme.Accent : Theme.Dim, top: 3));
            }
            foreach (Control c in Controls) HookClick(c);
            ResumeLayout(true);
            Place();
        }
        return items.All(i => i.Done);
    }

    void HookClick(Control c)
    {
        c.Click -= Dismiss;
        c.Click += Dismiss;
        foreach (Control child in c.Controls) HookClick(child);
    }

    void Dismiss(object? sender, EventArgs e) => Close();

    protected override void OnLoad(EventArgs e) { base.OnLoad(e); Place(); }

    void Place()
    {
        if (!IsHandleCreated || Location.X < -10000) return; // off screen: being rendered by --snapshot
        var area = Screen.PrimaryScreen!.WorkingArea;
        int gap = 16 * DeviceDpi / 96;
        Location = new Point(area.Right - Width - gap, area.Bottom - Height - gap);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}
