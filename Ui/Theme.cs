using System.Runtime.InteropServices;

namespace WinTile.Ui;

/// <summary>Dark look shared by the settings and welcome windows.</summary>
static class Theme
{
    public static readonly Color Bg = Color.FromArgb(24, 24, 27);
    public static readonly Color Side = Color.FromArgb(19, 19, 22);
    public static readonly Color Field = Color.FromArgb(39, 39, 44);
    public static readonly Color Line = Color.FromArgb(58, 58, 66);
    public static readonly Color Text = Color.FromArgb(236, 236, 240);
    public static readonly Color Dim = Color.FromArgb(150, 150, 160);
    public static readonly Color Accent = Color.FromArgb(0x33, 0xcc, 0xff);
    public static readonly Color AccentText = Color.FromArgb(10, 18, 24);

    public static readonly Font Body = new("Segoe UI", 9.75f);
    public static readonly Font Small = new("Segoe UI", 8.75f);
    public static readonly Font H1 = new("Segoe UI Semibold", 17f);
    public static readonly Font H2 = new("Segoe UI Semibold", 11f);
    public static readonly Font Mono = new("Cascadia Mono", 9.5f);

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string? app, string? idList);

    /// <summary>Dark scrollbars for a control and everything inside it (grids, lists, scrolling panels).</summary>
    public static void DarkScrollbars(Control root)
    {
        void Hook(Control c)
        {
            if (c.IsHandleCreated) SetWindowTheme(c.Handle, "DarkMode_Explorer", null);
            c.HandleCreated += (_, _) => SetWindowTheme(c.Handle, "DarkMode_Explorer", null);
            foreach (Control child in c.Controls) Hook(child);
            c.ControlAdded += (_, e) => { if (e.Control != null) Hook(e.Control); };
        }
        Hook(root);
    }

    public static void Apply(Form f)
    {
        f.BackColor = Bg;
        f.ForeColor = Text;
        f.Font = Body;
        f.AutoScaleMode = AutoScaleMode.Dpi;
        f.HandleCreated += (_, _) => { int on = 1; DwmSetWindowAttribute(f.Handle, 20, ref on, 4); };
        try
        {
            using var s = typeof(Theme).Assembly.GetManifestResourceStream("wintile.ico");
            if (s != null) f.Icon = new Icon(s);
        }
        catch { }
    }

    public static Label Label(string text, Font? font = null, Color? color = null, int top = 0, int bottom = 0, int maxWidth = 0) => new()
    {
        Text = text,
        AutoSize = true,
        Font = font ?? Body,
        ForeColor = color ?? Text,
        Margin = new Padding(0, top, 0, bottom),
        MaximumSize = maxWidth > 0 ? new Size(maxWidth, 0) : Size.Empty,
    };

    public static Button Button(string text, bool primary = false)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Field,
            ForeColor = primary ? AccentText : Text,
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(0, 0, 8, 0),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderColor = primary ? Accent : Line;
        b.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(0x5c, 0xd8, 0xff) : Color.FromArgb(52, 52, 58);
        return b;
    }

    public static CheckBox Check(string text, bool value) => new()
    {
        Text = text,
        Checked = value,
        AutoSize = true,
        ForeColor = Text,
        Margin = new Padding(0, 10, 0, 0),
        Cursor = Cursors.Hand,
    };

    public static NumericUpDown Number(decimal value, decimal min, decimal max, decimal step = 1, int decimals = 0) => new()
    {
        Minimum = min,
        Maximum = max,
        Value = Math.Clamp(value, min, max),
        Increment = step,
        DecimalPlaces = decimals,
        Width = 80,
        BackColor = Field,
        ForeColor = Text,
        BorderStyle = BorderStyle.FixedSingle,
    };

    public static ComboBox Combo(IEnumerable<string> items, string selected)
    {
        var c = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Field,
            ForeColor = Text,
            Width = 220,
        };
        c.Items.AddRange(items.Cast<object>().ToArray());
        c.SelectedItem = selected;
        if (c.SelectedIndex < 0 && c.Items.Count > 0) c.SelectedIndex = 0;
        return c;
    }

    public static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0, 8, 0, 0),
            BackColor = Color.Transparent,
        };
        p.Controls.AddRange(controls);
        return p;
    }

    public static void Grid(DataGridView g)
    {
        g.BackgroundColor = Field;
        g.BorderStyle = BorderStyle.None;
        g.GridColor = Line;
        g.EnableHeadersVisualStyles = false;
        g.RowHeadersVisible = false;
        g.AllowUserToResizeRows = false;
        g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        g.ColumnHeadersDefaultCellStyle.BackColor = Side;
        g.ColumnHeadersDefaultCellStyle.ForeColor = Dim;
        g.ColumnHeadersDefaultCellStyle.SelectionBackColor = Side;
        g.ColumnHeadersDefaultCellStyle.Font = Small;
        g.ColumnHeadersDefaultCellStyle.Padding = new Padding(4);
        g.DefaultCellStyle.BackColor = Field;
        g.DefaultCellStyle.ForeColor = Text;
        g.DefaultCellStyle.SelectionBackColor = Color.FromArgb(30, 80, 100);
        g.DefaultCellStyle.SelectionForeColor = Text;
        g.DefaultCellStyle.Padding = new Padding(4, 2, 4, 2);
        g.RowTemplate.Height = 28;
        g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        g.DataError += (_, e) => e.ThrowException = false;
    }

    public static ListBox List(IEnumerable<string> items)
    {
        var l = new ListBox
        {
            BackColor = Field,
            ForeColor = Text,
            BorderStyle = BorderStyle.None,
            Width = 360,
            Height = 96,
            IntegralHeight = false,
        };
        l.Items.AddRange(items.Cast<object>().ToArray());
        return l;
    }

    /// <summary>Tiny text prompt.</summary>
    public static string? Prompt(IWin32Window owner, string title, string text)
    {
        using var f = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(16),
        };
        Apply(f);
        var box = new TextBox { Width = 320, BackColor = Field, ForeColor = Text, BorderStyle = BorderStyle.FixedSingle };
        var ok = Button("OK", true); ok.DialogResult = DialogResult.OK;
        var cancel = Button("Cancel"); cancel.DialogResult = DialogResult.Cancel;
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        flow.Controls.Add(Label(text, bottom: 6, maxWidth: 320));
        flow.Controls.Add(box);
        flow.Controls.Add(Row(ok, cancel));
        f.Controls.Add(flow);
        f.AcceptButton = ok; f.CancelButton = cancel;
        return f.ShowDialog(owner) == DialogResult.OK && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }
}
