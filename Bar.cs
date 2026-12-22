using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace WinTile;

/// <summary>Keeps one workspace strip inside every Windows taskbar.</summary>
public sealed class BarManager : IDisposable
{
    readonly Tiler tiler;
    readonly List<TaskbarBar> bars = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1500 };
    bool enabled = true;

    public BarManager(Tiler tiler)
    {
        this.tiler = tiler;
        tiler.Changed += () => { foreach (var b in bars) b.Refresh(false); };
        timer.Tick += (_, _) => Sync();
    }

    public void Start() { Sync(); timer.Start(); }

    public void SetEnabled(bool on) { enabled = on; Sync(); }

    public void Sync()
    {
        try
        {
            if (!enabled || !tiler.Config.Bar || !tiler.Running) { Clear(); return; }
            var trays = FindTaskbars();
            foreach (var b in bars.ToList())
                if (!trays.Contains(b.Taskbar) || !b.Alive) { b.Dispose(); bars.Remove(b); }
            foreach (var t in trays)
                if (!bars.Any(b => b.Taskbar == t)) bars.Add(new TaskbarBar(tiler, t));
            foreach (var b in bars) b.Refresh(true);
        }
        catch (Exception e) { Log.Write($"bar error: {e}"); }
    }

    void Clear()
    {
        foreach (var b in bars) b.Dispose();
        bars.Clear();
    }

    static List<IntPtr> FindTaskbars()
    {
        var list = new List<IntPtr>();
        var main = Native.FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) list.Add(main);
        Native.EnumWindows((h, _) =>
        {
            if (Native.ClassOf(h) == "Shell_SecondaryTrayWnd") list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public void Dispose() { timer.Stop(); Clear(); }
}

/// <summary>A child window living inside the taskbar: hides with it (autohide, fullscreen games).</summary>
public sealed class TaskbarBar : NativeWindow, IDisposable
{
    const int WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014, WM_LBUTTONUP = 0x0202, WM_MOUSEACTIVATE = 0x0021;
    const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000;
    static readonly Color Key = Color.FromArgb(255, 0, 255);

    readonly Tiler tiler;
    public readonly IntPtr Taskbar;
    IntPtr hMon;
    string signature = "";
    Bitmap? buffer;
    readonly List<(Rectangle r, int id)> hits = new();

    [StructLayout(LayoutKind.Sequential)]
    struct PAINTSTRUCT { public IntPtr hdc; public bool fErase; public RECT rc; public bool fRestore, fIncUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] reserved; }
    [DllImport("user32.dll")] static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);

    public TaskbarBar(Tiler tiler, IntPtr taskbar)
    {
        this.tiler = tiler;
        Taskbar = taskbar;
        CreateHandle(new CreateParams
        {
            Parent = taskbar,
            Style = WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
            ExStyle = (int)Native.WS_EX_LAYERED,
            X = 0, Y = 0, Width = 1, Height = 1,
        });
        uint key = (uint)(Key.R | (Key.G << 8) | (Key.B << 16));
        Native.SetLayeredWindowAttributes(Handle, key, 255, 0x1 /*LWA_COLORKEY*/);
        Log.Write($"bar attached to taskbar {taskbar}");
    }

    public bool Alive => Handle != IntPtr.Zero && Native.IsWindow(Taskbar) && Native.IsWindow(Handle);

    List<(int id, bool active, bool occupied)> Items()
    {
        var mon = tiler.Monitors.FirstOrDefault(m => m.Handle == hMon);
        var list = new List<(int, bool, bool)>();
        if (mon == null) return list;
        foreach (var ws in tiler.Workspaces)
        {
            bool active = mon.Active == ws;
            bool mine = ws.Mon == mon || (ws.Mon == null && ws.Windows.Count > 0);
            if (active || (mine && ws.Windows.Count > 0))
                list.Add((ws.Id, active, ws.Windows.Count > 0));
        }
        return list;
    }

    public void Refresh(bool reposition)
    {
        if (!Alive) return;
        hMon = Native.MonitorFromWindow(Taskbar, Native.MONITOR_DEFAULTTONEAREST);
        var items = Items();
        Native.GetClientRect(Taskbar, out var tb);
        double scale = Math.Max(1.0, Native.GetDpiForWindow(Taskbar) / 96.0);
        int barH = Math.Min(tb.Height, tb.Width); // vertical taskbars: keep it square-ish
        int pillH = Math.Max(16, (int)(barH * 0.56));
        int pillW = (int)(pillH * 1.3);
        int gap = (int)(5 * scale);
        int width = Math.Max(1, items.Count * pillW + Math.Max(0, items.Count - 1) * gap);
        int x = PickX(width, gap * 3, scale, tb.Width);
        string sig = string.Join(",", items.Select(i => $"{i.id}{(i.active ? "*" : "")}{(i.occupied ? "+" : "")}")) + $"|{tb.Width}x{tb.Height}|{x}|{tiler.Config.ActiveBorder}";

        if (sig != signature || buffer == null)
        {
            if (sig.Split('|')[0] != signature.Split('|')[0]) Log.Write($"bar {Taskbar}: {sig.Split('|')[0]}");
            signature = sig;
            Render(items, width, barH, pillW, pillH, gap, scale);
            Native.SetWindowPos(Handle, Native.HWND_TOP, x, 0, width, barH, Native.SWP_NOACTIVATE);
            Native.InvalidateRect(Handle, IntPtr.Zero, false);
        }
        else if (reposition)
        {
            // keep us above the taskbar's own (XAML) content
            Native.SetWindowPos(Handle, Native.HWND_TOP, x, 0, width, barH, Native.SWP_NOACTIVATE);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);

    int PickX(int width, int gap, double scale, int taskbarWidth)
    {
        int left = (int)(tiler.Config.BarOffset * scale);
        if (!string.Equals(tiler.Config.BarPosition, "icons", StringComparison.OrdinalIgnoreCase)) return left;
        // the app-icon strip: ReBarWindow32 on the main taskbar, WorkerW on secondary ones
        var strip = FindWindowEx(Taskbar, IntPtr.Zero, "ReBarWindow32", null);
        if (strip == IntPtr.Zero) strip = FindWindowEx(Taskbar, IntPtr.Zero, "WorkerW", null);
        if (strip == IntPtr.Zero) return left;
        var tr = Native.WindowRect(Taskbar);
        var sr = Native.WindowRect(strip);
        int stripLeft = sr.Left - tr.Left, stripRight = sr.Right - tr.Left;
        if (sr.Width <= 0) return left;
        // Windows 11 draws Start and the icons in XAML, and the strip window's edge doesn't always
        // match where they really are: ask UI Automation where the Start button is.
        int? start = StartButtonLeft(sr, tr) is int s ? s - tr.Left : null;
        bool centered = (start ?? stripLeft) > taskbarWidth / 4;
        // centered icons: sit just left of them (and of Start); left-aligned icons: just right of them
        int x = centered ? Math.Min(stripLeft, start ?? int.MaxValue) - gap - width : stripRight + gap;
        return Math.Max(0, x);
    }

    // UI Automation is slow and crosses into Explorer: ask again only when the taskbar layout moves.
    string startKey = "";
    int? startLeft;
    DateTime startAsked;

    int? StartButtonLeft(RECT strip, RECT taskbar)
    {
        string key = $"{strip.Left},{strip.Right},{taskbar.Left},{taskbar.Right}";
        if (key == startKey && DateTime.UtcNow - startAsked < TimeSpan.FromSeconds(30)) return startLeft;
        startKey = key;
        startAsked = DateTime.UtcNow;
        try
        {
            int? found = Uia.StartButtonLeft(Taskbar);
            if (found != startLeft) Log.Write($"bar {Taskbar}: start button at {found?.ToString() ?? "?"}, strip {strip.Left}-{strip.Right}");
            startLeft = found;
        }
        catch (Exception e) { startLeft = null; Log.Write($"bar: start button lookup failed: {e.Message}"); }
        return startLeft;
    }

    void Render(List<(int id, bool active, bool occupied)> items, int width, int height, int pillW, int pillH, int gap, double scale)
    {
        buffer?.Dispose();
        buffer = new Bitmap(width, height);
        hits.Clear();
        var accent = ParseHex(tiler.Config.ActiveBorder, Color.FromArgb(0x33, 0xcc, 0xff));
        using var g = Graphics.FromImage(buffer);
        g.Clear(Key);
        g.SmoothingMode = SmoothingMode.None; // anti-aliased edges would blend into the color key
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Segoe UI Semibold", pillH * 0.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        int y = (height - pillH) / 2;
        int x = 0;
        int radius = Math.Max(2, (int)(4 * scale));
        foreach (var it in items)
        {
            var rect = new Rectangle(x, y, pillW, pillH);
            var bg = it.active ? accent : Color.FromArgb(0x3a, 0x3a, 0x3a);
            var fg = it.active ? Color.FromArgb(0x10, 0x10, 0x10) : Color.FromArgb(0xe8, 0xe8, 0xe8);
            using (var path = Rounded(rect, radius))
            using (var b = new SolidBrush(bg))
                g.FillPath(b, path);
            using (var tb = new SolidBrush(fg))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString((it.id % 10 == 0 && it.id == 10) ? "10" : it.id.ToString(), font, tb, rect, sf);
            hits.Add((rect, it.id));
            x += pillW + gap;
        }
    }

    static GraphicsPath Rounded(Rectangle r, int rad)
    {
        var p = new GraphicsPath();
        int d = rad * 2;
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d - 1, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d - 1, r.Bottom - d - 1, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d - 1, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static Color ParseHex(string s, Color fallback)
    {
        s = s.TrimStart('#');
        return s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v)
            ? Color.FromArgb((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF) : fallback;
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_ERASEBKGND:
                m.Result = new IntPtr(1);
                return;
            case WM_PAINT:
                var hdc = BeginPaint(m.HWnd, out var ps);
                try
                {
                    if (buffer != null)
                    {
                        using var g = Graphics.FromHdc(hdc);
                        g.DrawImage(buffer, new Rectangle(0, 0, buffer.Width, buffer.Height));
                    }
                }
                finally { EndPaint(m.HWnd, ref ps); }
                m.Result = IntPtr.Zero;
                return;
            case WM_MOUSEACTIVATE:
                m.Result = new IntPtr(3); // MA_NOACTIVATE
                return;
            case WM_LBUTTONUP:
                int px = (short)((long)m.LParam & 0xFFFF), py = (short)(((long)m.LParam >> 16) & 0xFFFF);
                foreach (var (r, id) in hits)
                    if (r.Contains(px, py)) { tiler.ClickWorkspace(hMon, id); break; }
                return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
        buffer?.Dispose();
        buffer = null;
    }
}

/// <summary>
/// Just enough of Windows UI Automation (UIAutomationCore COM) to find the taskbar's Start button.
/// Declared by hand: System.Windows.Automation would pull all of WPF into the exe (+24 MB).
/// Only the vtable order matters for the placeholder methods.
/// </summary>
static class Uia
{
    const int TreeScope_Descendants = 4;
    const int UIA_BoundingRectanglePropertyId = 30001;
    const int UIA_AutomationIdPropertyId = 30011;

    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")] class CUIAutomation { }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationCondition { }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation
    {
        void _CompareElements(); void _CompareRuntimeIds(); void _GetRootElement();
        IUIAutomationElement ElementFromHandle(IntPtr hwnd);
        void _ElementFromPoint(); void _GetFocusedElement(); void _GetRootElementBuildCache();
        void _ElementFromHandleBuildCache(); void _ElementFromPointBuildCache(); void _GetFocusedElementBuildCache();
        void _CreateTreeWalker(); void _ControlViewWalker(); void _ContentViewWalker(); void _RawViewWalker();
        void _RawViewCondition(); void _ControlViewCondition(); void _ContentViewCondition();
        void _CreateCacheRequest(); void _CreateTrueCondition(); void _CreateFalseCondition();
        IUIAutomationCondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement
    {
        void _SetFocus(); void _GetRuntimeId();
        IUIAutomationElement? FindFirst(int scope, IUIAutomationCondition condition);
        void _FindAll(); void _FindFirstBuildCache(); void _FindAllBuildCache(); void _BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int propertyId);
    }

    static IUIAutomation? uia;

    /// <summary>Screen x of the Start button's left edge, or null (Windows 10, Explorer restarting, …).</summary>
    public static int? StartButtonLeft(IntPtr taskbar)
    {
        uia ??= (IUIAutomation)new CUIAutomation();
        var root = uia.ElementFromHandle(taskbar);
        var cond = uia.CreatePropertyCondition(UIA_AutomationIdPropertyId, "StartButton");
        var start = root.FindFirst(TreeScope_Descendants, cond);
        // the rectangle comes back as double[] { left, top, width, height } in physical pixels
        if (start?.GetCurrentPropertyValue(UIA_BoundingRectanglePropertyId) is double[] { Length: 4 } r && r[2] > 0)
            return (int)r[0];
        return null;
    }
}
