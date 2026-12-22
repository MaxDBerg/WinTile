namespace WinTile;

public sealed class Tiler
{
    readonly List<Display> monitors = new();
    Workspace[] workspaces = Array.Empty<Workspace>();
    readonly Dictionary<IntPtr, Win> wins = new();
    readonly Dictionary<uint, (string name, bool elevated)> procCache = new();
    readonly List<IntPtr> hooks = new();
    readonly HashSet<IntPtr> raisedDialogs = new();
    Native.WinEventProc? eventProc;
    Display focusedMon = null!;
    Config cfg;
    uint activeColor, inactiveColor;
    bool running;
    bool fromKeyboard; // a hotkey command is running: warp cursor to what gets focused

    bool dragging; IntPtr dragHwnd; RECT dragStart;
    long suppressUntil;
    string lastFgClass = "";
    IntPtr borderHwnd;
    int hiddenY;

    readonly System.Windows.Forms.Timer fixTimer = new() { Interval = 120 };
    readonly HashSet<Workspace> pendingFix = new();

    readonly System.Windows.Forms.Timer hoverTimer = new() { Interval = 25 };
    POINT lastCursor;
    IntPtr hoverRoot;
    bool hoverPending;

    // ---- app memory (which workspace each app lives on, across reboots) ----
    readonly AppMemory memory = AppMemory.Load();
    readonly Dictionary<string, string?> launchCache = new(StringComparer.OrdinalIgnoreCase);
    readonly System.Windows.Forms.Timer memDirtyTimer = new() { Interval = 2000 };
    readonly System.Windows.Forms.Timer memLiveTimer = new() { Interval = 15000 };
    readonly System.Windows.Forms.Timer gameTimer = new() { Interval = 1000 };
    long restoreUntil;   // login restore phase: new windows go back to their remembered workspace
    long seq;
    bool InRestorePhase => Environment.TickCount64 < restoreUntil;

    static readonly bool SelfElevated = Native.IsElevated((uint)Environment.ProcessId);
    static readonly uint SelfPid = (uint)Environment.ProcessId;

    /// <summary>reload / pause / quit are handled by the app.</summary>
    public event Action<string>? AppCommand;
    /// <summary>Workspace/window state may have changed (for the bar).</summary>
    public event Action? Changed;

    public IReadOnlyList<Display> Monitors => monitors;
    public IReadOnlyList<Workspace> Workspaces => workspaces;
    public Config Config => cfg;
    public bool Running => running;

    static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "TaskListThumbnailWnd", "XamlExplorerHostIslandWindow",
        "MultitaskingViewFrame", "TaskSwitcherWnd", "ForegroundStaging", "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
    };

    public Tiler(Config cfg)
    {
        this.cfg = cfg;
        ApplyColors();
        fixTimer.Tick += (_, _) => { fixTimer.Stop(); FlushFixes(); };
        hoverTimer.Tick += (_, _) =>
        {
            try { HoverTick(); } catch (Exception e) { Log.Write($"hover error: {e}"); }
        };
        memDirtyTimer.Tick += (_, _) => { memDirtyTimer.Stop(); SaveMemory(); };
        gameTimer.Tick += (_, _) =>
        {
            try { MinimizeAwayGames(); } catch (Exception e) { Log.Write($"game timer error: {e}"); }
        };
        bool wasRestoring = false;
        memLiveTimer.Tick += (_, _) =>
        {
            if (InRestorePhase) { wasRestoring = true; return; }
            if (wasRestoring) { wasRestoring = false; Log.Write("login restore phase over"); SaveMemory(); return; }
            TouchMemory();
        };
    }

    // =====================================================================
    // app memory
    // =====================================================================

    /// <summary>Snapshot for the settings window: app -> (workspaces, reopens at login).</summary>
    public List<(string App, string Workspaces, bool Reopens)> RememberedApps() =>
        memory.Apps.OrderBy(a => a.Value.Workspaces.FirstOrDefault()).ThenBy(a => a.Key)
            .Select(a => (a.Key, string.Join(", ", a.Value.Workspaces), a.Value.Open && !string.IsNullOrEmpty(a.Value.Launch)))
            .ToList();

    public void ForgetApp(string app)
    {
        if (memory.Apps.Remove(app)) memory.Save();
    }

    /// <summary>Exe names of the windows WinTile manages right now.</summary>
    public List<string> OpenApps() =>
        wins.Values.Select(w => w.Process).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToList();

    void MemoryDirty()
    {
        if (!running || InRestorePhase) return;
        memDirtyTimer.Stop();
        memDirtyTimer.Start();
    }

    /// <summary>Mark every app that has a window right now as "seen now" (in memory only).</summary>
    void TouchMemory()
    {
        var now = DateTime.UtcNow;
        foreach (var w in wins.Values)
            if (w.Process.Length > 0 && memory.Apps.TryGetValue(w.Process, out var e)) e.LastSeenUtc = now;
    }

    void SaveMemory()
    {
        if (InRestorePhase) return; // don't overwrite last session while it is being restored
        var now = DateTime.UtcNow;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in wins.Values.Where(w => w.Process.Length > 0).GroupBy(w => w.Process, StringComparer.OrdinalIgnoreCase))
        {
            var list = g.OrderBy(w => w.Seq).ToList();
            if (!memory.Apps.TryGetValue(g.Key, out var e)) memory.Apps[g.Key] = e = new AppMemory.AppEntry();
            e.Workspaces = list.Select(w => w.Ws.Id).ToList();
            e.Floating = list.Select(w => w.Floating).ToList();
            e.Open = true;
            e.LastSeenUtc = now;
            bool game = list.Any(w => w.Game || w.ForcedGame);
            if (!launchCache.TryGetValue(g.Key, out var launch))
            {
                launch = game ? null : AppMemory.LaunchCommand(list[0].Hwnd);
                launchCache[g.Key] = launch;
            }
            e.Launch = game ? null : launch ?? e.Launch;
            present.Add(g.Key);
        }
        foreach (var (name, e) in memory.Apps)
            if (!present.Contains(name))
                e.Open = (now - e.LastSeenUtc).TotalSeconds < 30; // closed in the last 30s = closed by shutdown
        memory.Save();
    }

    /// <summary>Apps (exe names) coming back after signing in: started by us or by Windows.</summary>
    readonly HashSet<string> restoring = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Apps that have shown a window since signing in (even if closed again since).</summary>
    readonly HashSet<string> cameBack = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Apps left to Windows at sign-in: exe name -> how to start it if Windows never does.</summary>
    readonly Dictionary<string, string> leftToWindows = new(StringComparer.OrdinalIgnoreCase);

    static bool IsRunning(string exeName) =>
        System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exeName)).Length > 0;

    /// <summary>Reopen the apps that were open last session (not games, not system apps, not running ones).</summary>
    /// <param name="windowsStarts">At sign-in: commands Windows is about to start by itself. Those apps are left to Windows.</param>
    public void ReopenLastSession(List<string>? windowsStarts = null)
    {
        foreach (var (name, e) in Reopenable())
        {
            var (file, _) = SplitCommand(e.Launch!);
            if (!File.Exists(file)) { Log.Write($"reopen: {file} missing, skipped"); continue; }
            var byWindows = WindowsCommand(file, windowsStarts);
            // "steam.exe -silent" only goes to the tray: no window to wait for
            if (InRestorePhase && (byWindows == null || !StartsQuietly(byWindows))) restoring.Add(name);
            if (IsRunning(name)) continue;
            if (byWindows != null) { Log.Write($"reopen: {name} left to Windows"); leftToWindows[name] = e.Launch!; continue; }
            Log.Write($"reopen: {e.Launch}");
            Exec(e.Launch!);
        }
    }

    /// <summary>Start the apps that were left to Windows but never came. Ones the user closed again stay closed.</summary>
    public void StartMissingApps()
    {
        foreach (var (name, cmd) in leftToWindows)
        {
            if (cameBack.Contains(name) || IsRunning(name)) continue;
            Log.Write($"Windows didn't start {name}, starting it: {cmd}");
            Exec(cmd);
        }
        leftToWindows.Clear();
    }

    /// <summary>Apps that come back at the next sign-in: open now (or at shutdown), and we know how to start them.</summary>
    IEnumerable<KeyValuePair<string, AppMemory.AppEntry>> Reopenable() =>
        !cfg.ReopenApps ? [] : memory.Apps.Where(a => a.Value.Open && !string.IsNullOrEmpty(a.Value.Launch) &&
            !cfg.IgnoreProcesses.Contains(a.Key, StringComparer.OrdinalIgnoreCase) &&
            !cfg.GameProcesses.Contains(a.Key, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Apps (exe names) that both Windows and WinTile would open at sign-in. WinTile lets Windows do it, which is slower.
    /// Not the ones Windows starts in the tray ("steam.exe -silent"): there the user wants something else from it.
    /// </summary>
    public List<string> OpenedTwice(List<string> windowsStarts) =>
        Reopenable().Where(a => WindowsCommand(SplitCommand(a.Value.Launch!).file, windowsStarts) is string c && !StartsQuietly(c))
            .Select(a => a.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The apps out of <paramref name="apps"/> the user hasn't been told about yet. Marks them as told.</summary>
    public List<string> NotYetHinted(List<string> apps)
    {
        var fresh = apps.Where(a => memory.Apps.TryGetValue(a, out var e) && !e.OverlapHinted).ToList();
        foreach (var a in fresh) memory.Apps[a].OverlapHinted = true;
        if (fresh.Count > 0) memory.Save();
        return fresh;
    }

    static readonly string[] QuietStart = { "silent", "minimized", "hidden", "background" };
    static bool StartsQuietly(string command) => QuietStart.Any(q => command.Contains(q, StringComparison.OrdinalIgnoreCase));

    /// <summary>The command with which Windows starts this exe at sign-in, or null if it doesn't.</summary>
    static string? WindowsCommand(string file, List<string>? windowsStarts) =>
        Path.IsPathRooted(file) ? windowsStarts?.FirstOrDefault(c => c.Contains(file, StringComparison.OrdinalIgnoreCase)) : null;

    /// <summary>For the restore card: each app coming back, its workspace, and whether its window is there yet.</summary>
    public List<(string App, int Workspace, bool Done)> RestoreProgress() =>
        restoring.Where(memory.Apps.ContainsKey).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Select(n =>
        {
            var w = wins.Values.FirstOrDefault(x => string.Equals(x.Process, n, StringComparison.OrdinalIgnoreCase));
            return (Path.GetFileNameWithoutExtension(n), w?.Ws.Id ?? memory.Apps[n].Workspaces.FirstOrDefault(), cameBack.Contains(n));
        }).ToList();

    void ApplyColors()
    {
        activeColor = Config.ParseColor(cfg.ActiveBorder, 0xFFFFFFFF);
        inactiveColor = Config.ParseColor(cfg.InactiveBorder, 0xFFFFFFFF);
    }

    // =====================================================================
    // lifecycle
    // =====================================================================

    /// <param name="restoreSession">Logging in: put apps back on last session's workspaces for a few minutes.</param>
    public void Start(bool restoreSession = false)
    {
        running = true;
        restoreUntil = restoreSession ? Environment.TickCount64 + 5 * 60_000 : 0;
        memLiveTimer.Start();
        workspaces = Enumerable.Range(1, cfg.Workspaces).Select(i => new Workspace { Id = i }).ToArray();
        monitors.Clear();
        RefreshMonitors();
        Native.GetCursorPos(out var pt);
        lastCursor = pt;
        focusedMon = MonitorAt(pt.X, pt.Y);

        // put workspaces back where they were last time WinTile ran (this boot)
        var state = SavedState.Take();
        var savedWins = new Dictionary<long, SavedWindow>();
        if (state != null)
        {
            foreach (var (id, dev) in state.WorkspaceMonitor)
            {
                var m = monitors.FirstOrDefault(x => x.Device == dev);
                if (m != null && id >= 1 && id <= workspaces.Length) workspaces[id - 1].Mon = m;
            }
            foreach (var (dev, id) in state.Active)
            {
                var m = monitors.FirstOrDefault(x => x.Device == dev);
                if (m == null || id < 1 || id > workspaces.Length) continue;
                var t = workspaces[id - 1];
                if (monitors.Any(x => x != m && x.Active == t)) continue;
                if (m.Active != null && m.Active != t && m.Active.Mon == m && !state.WorkspaceMonitor.ContainsKey(m.Active.Id))
                    m.Active.Mon = null;
                t.Mon = m;
                m.Active = t;
            }
            foreach (var sw in state.Windows) savedWins[sw.Hwnd] = sw;
        }

        // adopt existing windows, bottom of z-order first so the top window ends up focused
        var found = new List<IntPtr>();
        Native.EnumWindows((h, _) => { found.Add(h); return true; }, IntPtr.Zero);
        found.Reverse();
        foreach (var h in found)
        {
            if (!IsManageable(h, out var cls, out var proc)) continue;
            if (savedWins.TryGetValue((long)h, out var sw) && string.Equals(sw.Process, proc, StringComparison.OrdinalIgnoreCase) &&
                sw.Workspace >= 1 && sw.Workspace <= workspaces.Length)
            {
                var w = Manage(h, cls, proc, workspaces[sw.Workspace - 1], useRules: false);
                if (!w.Game && w.Floating != sw.Floating)
                {
                    if (sw.Floating) { RemoveTiled(w.Ws, w); w.Floating = true; w.FloatRect = Native.WindowRect(h); }
                    else { w.Floating = false; InsertTiled(w.Ws, w, null); }
                }
                continue;
            }
            var r = Native.FrameRect(h);
            var mon = monitors.FirstOrDefault(m => m.Bounds.Contains(r.CenterX, r.CenterY)) ?? focusedMon;
            Manage(h, cls, proc, mon.Active);
        }
        if (state != null) Log.Write($"restored layout of {savedWins.Count} window(s)");

        var fg = Native.GetForegroundWindow();
        if (wins.TryGetValue(fg, out var fw)) MarkFocused(fw);

        foreach (var ws in workspaces) Apply(ws);

        eventProc = OnEvent;
        uint[] events =
        {
            Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_MOVESIZESTART, Native.EVENT_SYSTEM_MOVESIZEEND,
            Native.EVENT_SYSTEM_MINIMIZESTART, Native.EVENT_SYSTEM_MINIMIZEEND, Native.EVENT_OBJECT_DESTROY,
            Native.EVENT_OBJECT_SHOW, Native.EVENT_OBJECT_HIDE, Native.EVENT_OBJECT_LOCATIONCHANGE,
            Native.EVENT_OBJECT_NAMECHANGE, Native.EVENT_OBJECT_CLOAKED, Native.EVENT_OBJECT_UNCLOAKED,
        };
        foreach (var e in events)
            hooks.Add(Native.SetWinEventHook(e, e, IntPtr.Zero, eventProc, 0, 0,
                Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS));

        hoverTimer.Start();
        Log.Write($"started: {monitors.Count} monitor(s), {wins.Count} window(s), elevated={SelfElevated}");
        Changed?.Invoke();
    }

    /// <summary>Unhook and put every window back on screen. Safe to call more than once.</summary>
    public void Stop()
    {
        if (!running) return;
        running = false;
        foreach (var h in hooks) Native.UnhookWinEvent(h);
        hooks.Clear();
        fixTimer.Stop();
        hoverTimer.Stop();
        memDirtyTimer.Stop();
        memLiveTimer.Stop();
        gameTimer.Stop();
        SaveMemory();
        SaveState();
        RestoreAll();
        wins.Clear();
        foreach (var ws in workspaces) { ws.Root = null; ws.Windows.Clear(); ws.Focused = null; ws.Fullscreen = null; }
        Changed?.Invoke();
    }

    void SaveState()
    {
        var s = new SavedState();
        foreach (var ws in workspaces)
            if (ws.Mon != null) s.WorkspaceMonitor[ws.Id] = ws.Mon.Device;
        foreach (var m in monitors)
            if (m.Active != null) s.Active[m.Device] = m.Active.Id;
        foreach (var w in wins.Values)
            s.Windows.Add(new SavedWindow { Hwnd = (long)w.Hwnd, Process = w.Process, Workspace = w.Ws.Id, Floating = w.Floating });
        s.Save();
    }

    void RestoreAll()
    {
        foreach (var w in wins.Values.ToList())
        {
            try
            {
                if (!Native.IsWindow(w.Hwnd)) continue;
                SetPinned(w, false);
                Native.SetBorderColor(w.Hwnd, 0xFFFFFFFF);
                ShowTab(w);
                if (!w.Hidden || w.Game) continue; // games stay minimized; reachable from the taskbar
                if (w.Floating) { SetPos(w.Hwnd, FitFloat(w, w.Ws.Mon ?? monitors[0]), false); }
                else
                {
                    ComputeLayout(w.Ws);
                    Place(w, Visual(w.Ws, w.Leaf!), false, false);
                }
            }
            catch { }
        }
    }

    public void Reload(Config newCfg)
    {
        bool wsCountChanged = newCfg.Workspaces != cfg.Workspaces;
        cfg = newCfg;
        ApplyColors();
        procCache.Clear();
        if (!running) return; // paused: picked up on next Start
        if (wsCountChanged)
        {
            Stop();
            Start();
            return;
        }
        foreach (var w in wins.Values) { w.HasTarget = false; if (!cfg.TaskbarPerWorkspace) ShowTab(w); }
        foreach (var ws in workspaces) Apply(ws);
        if (borderHwnd != IntPtr.Zero) Native.SetBorderColor(borderHwnd, activeColor);
    }

    // =====================================================================
    // monitors
    // =====================================================================

    public void RefreshMonitors()
    {
        var found = new List<Display>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr hdc, ref RECT r, IntPtr d) =>
        {
            var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (Native.GetMonitorInfo(h, ref mi))
            {
                double scale = Native.GetDpiForMonitor(h, 0, out uint dx, out _) == 0 ? dx / 96.0 : 1.0;
                found.Add(new Display { Handle = h, Device = mi.szDevice, Bounds = mi.rcMonitor, Work = mi.rcWork, Scale = scale });
            }
            return true;
        }, IntPtr.Zero);
        found = found.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();
        if (found.Count == 0) return;

        var old = monitors.ToList();
        monitors.Clear();
        foreach (var f in found)
        {
            var existing = old.FirstOrDefault(o => o.Device == f.Device);
            if (existing != null)
            {
                existing.Handle = f.Handle; existing.Bounds = f.Bounds; existing.Work = f.Work; existing.Scale = f.Scale;
                monitors.Add(existing);
                old.Remove(existing);
            }
            else monitors.Add(f);
        }

        foreach (var ws in workspaces)
            if (ws.Mon != null && !monitors.Contains(ws.Mon)) ws.Mon = monitors[0];

        foreach (var m in monitors)
        {
            if (m.Active != null && m.Active.Mon == m) continue;
            var ws = workspaces.FirstOrDefault(w => w.Mon == null)
                     ?? workspaces.FirstOrDefault(w => !monitors.Any(x => x.Active == w) && w.Windows.Count == 0)
                     ?? workspaces.FirstOrDefault(w => !monitors.Any(x => x.Active == w));
            if (ws == null) continue;
            ws.Mon = m;
            m.Active = ws;
        }

        hiddenY = monitors.Max(m => m.Bounds.Bottom) + 400;
        if (focusedMon == null || !monitors.Contains(focusedMon)) focusedMon = monitors[0];
    }

    public void OnDisplayChanged()
    {
        if (!running) return;
        RefreshMonitors();
        foreach (var w in wins.Values) w.HasTarget = false;
        foreach (var ws in workspaces) Apply(ws);
    }

    Display MonitorAt(int x, int y) =>
        monitors.FirstOrDefault(m => m.Bounds.Contains(x, y))
        ?? monitors.OrderBy(m => Math.Abs(m.Bounds.CenterX - x) + Math.Abs(m.Bounds.CenterY - y)).First();

    // =====================================================================
    // window filtering
    // =====================================================================

    (string name, bool elevated) ProcInfo(uint pid)
    {
        if (!procCache.TryGetValue(pid, out var info))
        {
            info = (Native.ProcessName(pid), !SelfElevated && Native.IsElevated(pid));
            procCache[pid] = info;
        }
        return info;
    }

    static bool HasCaption(IntPtr h) => (Native.Style(h) & Native.WS_CAPTION) == Native.WS_CAPTION;

    /// <summary>Window covers an entire monitor (taskbar included) — fullscreen game / video.</summary>
    bool CoversMonitor(IntPtr h)
    {
        var r = Native.WindowRect(h);
        foreach (var m in monitors)
        {
            var b = m.Bounds;
            if (r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom &&
                r.Width <= b.Width + 40 && r.Height <= b.Height + 40)
                return true;
        }
        return false;
    }

    bool LooksLikeGame(IntPtr h) => !HasCaption(h) && CoversMonitor(h);

    bool IsManageable(IntPtr h, out string cls, out string proc)
    {
        cls = ""; proc = "";
        if (!Native.IsWindow(h) || !Native.IsWindowVisible(h) || Native.IsIconic(h)) return false;
        if (Native.GetAncestor(h, Native.GA_ROOT) != h) return false;
        long style = Native.Style(h), ex = Native.ExStyle(h);
        if ((style & Native.WS_CHILD) != 0) return false;
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0 || (ex & Native.WS_EX_NOACTIVATE) != 0) return false;
        if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return false;
        bool caption = (style & Native.WS_CAPTION) == Native.WS_CAPTION;
        bool thick = (style & Native.WS_THICKFRAME) != 0;
        bool fullscreen = !caption && (ex & Native.WS_EX_TRANSPARENT) == 0 && CoversMonitor(h);
        if (!caption && !thick && !fullscreen) return false;
        if (Native.IsCloaked(h)) return false;
        if (Native.TitleOf(h).Length == 0) return false;
        cls = Native.ClassOf(h);
        if (cfg.IgnoreClasses.Contains(cls, StringComparer.OrdinalIgnoreCase)) return false;
        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid == SelfPid) return false;
        var info = ProcInfo(pid);
        proc = info.name;
        if (info.elevated) return false; // we couldn't move it anyway
        if (cfg.IgnoreProcesses.Contains(proc, StringComparer.OrdinalIgnoreCase)) return false;
        var r = Native.WindowRect(h);
        if (r.Width < 40 || r.Height < 40) return false;
        return true;
    }

    bool ShouldFloat(IntPtr h, string cls, string proc)
    {
        long style = Native.Style(h), ex = Native.ExStyle(h);
        if ((style & Native.WS_THICKFRAME) == 0) return true;   // fixed-size window
        if ((ex & Native.WS_EX_TOPMOST) != 0) return true;       // always-on-top / PiP
        if (cfg.FloatClasses.Contains(cls, StringComparer.OrdinalIgnoreCase)) return true;
        if (cfg.FloatProcesses.Contains(proc, StringComparer.OrdinalIgnoreCase)) return true;
        var title = Native.TitleOf(h);
        if (cfg.FloatTitles.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    // =====================================================================
    // manage / unmanage
    // =====================================================================

    WindowRule? MatchRule(IntPtr h, string cls, string proc)
    {
        if (cfg.Rules.Count == 0) return null;
        var title = Native.TitleOf(h);
        foreach (var r in cfg.Rules)
        {
            if (r.Process == null && r.Class == null && r.Title == null) continue;
            if (r.Process != null && !string.Equals(r.Process, proc, StringComparison.OrdinalIgnoreCase)) continue;
            if (r.Class != null && !string.Equals(r.Class, cls, StringComparison.OrdinalIgnoreCase)) continue;
            if (r.Title != null && !title.Contains(r.Title, StringComparison.OrdinalIgnoreCase)) continue;
            return r;
        }
        return null;
    }

    Win Manage(IntPtr h, string cls, string proc, Workspace ws, bool useRules = true)
    {
        var rule = useRules ? MatchRule(h, cls, proc) : null;
        bool? memFloat = null;
        bool reopened = false;
        if (rule?.Workspace is int rw && rw >= 1 && rw <= workspaces.Length) ws = workspaces[rw - 1];
        else if (useRules && InRestorePhase && proc.Length > 0 && memory.Apps.TryGetValue(proc, out var me))
        {
            // logging in: put the app back where it was last session (1st window -> 1st spot, ...)
            int slot = wins.Values.Count(x => string.Equals(x.Process, proc, StringComparison.OrdinalIgnoreCase));
            if (slot < me.Workspaces.Count && me.Workspaces[slot] >= 1 && me.Workspaces[slot] <= workspaces.Length)
            {
                ws = workspaces[me.Workspaces[slot] - 1];
                if (slot < me.Floating.Count) memFloat = me.Floating[slot];
                reopened = restoring.Contains(proc);
                Log.Write($"remembered: {proc} -> {ws}");
            }
        }
        var w = new Win { Hwnd = h, Class = cls, Process = proc, Ws = ws, Seq = ++seq };
        if (reopened) w.QuietUntil = Environment.TickCount64 + 5000;
        w.WasTopmost = (Native.ExStyle(h) & Native.WS_EX_TOPMOST) != 0;
        w.ForcedGame = cfg.GameProcesses.Contains(proc, StringComparer.OrdinalIgnoreCase);
        w.Game = w.ForcedGame || LooksLikeGame(h);
        if (!w.Game) w.Floating = rule?.Float ?? (memFloat == true ? true : ShouldFloat(h, cls, proc));
        ws.Windows.Add(w);
        if (w.Floating) w.FloatRect = Native.WindowRect(h);
        else if (w.Tiled) InsertTiled(ws, w, null);
        wins[h] = w;
        if (InRestorePhase) cameBack.Add(proc);
        Log.Write($"manage {w} -> {ws}{(w.Floating ? " (float)" : "")}{(w.Game ? " (game)" : "")}");
        return w;
    }

    void Unmanage(Win w)
    {
        if (!wins.Remove(w.Hwnd)) return;
        ShowTab(w); // if it comes back later it must have its button
        if (Native.IsWindow(w.Hwnd)) SetPinned(w, false);
        var ws = w.Ws;
        ws.Windows.Remove(w);
        RemoveTiled(ws, w);
        if (ws.Fullscreen == w) ws.Fullscreen = null;
        bool wasFocused = ws.Focused == w;
        if (wasFocused) ws.Focused = ws.Windows.FirstOrDefault();
        if (borderHwnd == w.Hwnd) borderHwnd = IntPtr.Zero;
        Log.Write($"unmanage {w}");
        Apply(ws);
        if (wasFocused && ws.Visible && ws.Mon == focusedMon)
        {
            var fg = Native.GetForegroundWindow();
            if (fg == w.Hwnd || fg == IntPtr.Zero || (wins.TryGetValue(fg, out var fgw) && !fgw.Ws.Visible) || !Native.IsWindowVisible(fg))
            {
                Suppress();
                FocusWs(ws);
            }
        }
    }

    void MakeGame(Win w)
    {
        var ws = w.Ws;
        if (ws.Fullscreen == w) ws.Fullscreen = null;
        RemoveTiled(ws, w);
        w.Floating = false;
        w.Game = true;
        Native.SetBorderColor(w.Hwnd, 0xFFFFFFFF);
        if (borderHwnd == w.Hwnd) borderHwnd = IntPtr.Zero;
        Log.Write($"went fullscreen -> game mode: {w}");
        Apply(ws);
    }

    void MakeNormal(Win w)
    {
        var ws = w.Ws;
        w.Game = false;
        w.Floating = MatchRule(w.Hwnd, w.Class, w.Process)?.Float ?? ShouldFloat(w.Hwnd, w.Class, w.Process);
        if (w.Floating) w.FloatRect = Native.WindowRect(w.Hwnd);
        else InsertTiled(ws, w, null);
        w.HasTarget = false;
        Log.Write($"left fullscreen -> normal: {w}");
        Apply(ws);
    }

    // =====================================================================
    // tree
    // =====================================================================

    void InsertTiled(Workspace ws, Win w, Win? near)
    {
        var leaf = new Node { Win = w };
        w.Leaf = leaf;
        if (ws.Root == null) { ws.Root = leaf; return; }
        ComputeLayout(ws);
        Node target =
            near?.Leaf != null && near.Ws == ws ? near.Leaf :
            ws.Focused != null && ws.Focused != w && ws.Focused.Leaf != null && ws.Focused.Ws == ws ? ws.Focused.Leaf :
            ws.Root.Leaves().Last();
        var parent = new Node
        {
            SideBySide = target.Rect.Width >= target.Rect.Height,
            Parent = target.Parent,
        };
        if (target.Parent == null) ws.Root = parent;
        else if (target.Parent.A == target) target.Parent.A = parent;
        else target.Parent.B = parent;
        parent.A = target; parent.B = leaf;
        target.Parent = parent; leaf.Parent = parent;
    }

    static void RemoveTiled(Workspace ws, Win w)
    {
        var leaf = w.Leaf;
        w.Leaf = null;
        if (leaf == null) return;
        var p = leaf.Parent;
        if (p == null) { if (ws.Root == leaf) ws.Root = null; return; }
        var sib = p.A == leaf ? p.B! : p.A!;
        var gp = p.Parent;
        sib.Parent = gp;
        if (gp == null) ws.Root = sib;
        else if (gp.A == p) gp.A = sib;
        else gp.B = sib;
    }

    static void SwapLeaves(Node a, Node b)
    {
        (a.Win, b.Win) = (b.Win, a.Win);
        a.Win!.Leaf = a;
        b.Win!.Leaf = b;
    }

    int Inner(Display m) => (int)Math.Round(cfg.GapsInner * m.Scale);
    int Outer(Display m) => (int)Math.Round(cfg.GapsOuter * m.Scale);

    void ComputeLayout(Workspace ws)
    {
        if (ws.Root == null) return;
        var m = ws.Mon ?? focusedMon ?? monitors[0];
        var r = m.Work.Shrink(Outer(m) - Inner(m));
        Layout(ws.Root, r, Inner(m));
    }

    /// <summary>Smallest slot size a subtree needs, from learned window minimums.</summary>
    static (int w, int h) Need(Node n, int gi)
    {
        if (n.IsLeaf)
        {
            var w = n.Win!;
            return (w.MinW > 0 ? w.MinW + 2 * gi : 0, w.MinH > 0 ? w.MinH + 2 * gi : 0);
        }
        var a = Need(n.A!, gi); var b = Need(n.B!, gi);
        return n.SideBySide ? (a.w + b.w, Math.Max(a.h, b.h)) : (Math.Max(a.w, b.w), a.h + b.h);
    }

    static int Split(int start, int size, double ratio, int needA, int needB)
    {
        int at = start + (int)Math.Round(size * ratio);
        if (needA + needB <= 0) return at;
        if (needA + needB <= size) return Math.Clamp(at, start + needA, start + size - needB);
        // can't satisfy both: share the overflow fairly
        return start + (int)Math.Round(size * (double)needA / (needA + needB));
    }

    static void Layout(Node n, RECT r, int gi)
    {
        n.Rect = r;
        if (n.IsLeaf) return;
        var na = Need(n.A!, gi); var nb = Need(n.B!, gi);
        if (n.SideBySide)
        {
            int x = Split(r.Left, r.Width, n.Ratio, na.w, nb.w);
            Layout(n.A!, new RECT(r.Left, r.Top, x, r.Bottom), gi);
            Layout(n.B!, new RECT(x, r.Top, r.Right, r.Bottom), gi);
        }
        else
        {
            int y = Split(r.Top, r.Height, n.Ratio, na.h, nb.h);
            Layout(n.A!, new RECT(r.Left, r.Top, r.Right, y), gi);
            Layout(n.B!, new RECT(r.Left, y, r.Right, r.Bottom), gi);
        }
    }

    /// <summary>
    /// A window took the position we gave it but stayed bigger: that's its minimum size.
    /// Remember it so the layout gives it room instead of letting it overlap a neighbour.
    /// </summary>
    bool LearnMinSizes(Workspace ws)
    {
        if (ws.Root == null) return false;
        bool learned = false;
        foreach (var leaf in ws.Root.Leaves())
        {
            var w = leaf.Win!;
            if (!w.HasVisual || w.Hidden || ws.Fullscreen == w) continue;
            if (Native.IsZoomed(w.Hwnd) || Native.IsIconic(w.Hwnd)) continue;
            var fr = Native.FrameRect(w.Hwnd);
            var want = w.LastVisual;
            if (Math.Abs(fr.Left - want.Left) > 3 || Math.Abs(fr.Top - want.Top) > 3) continue; // moved itself: not a min-size thing
            bool got = false;
            if (fr.Width > want.Width + 4 && fr.Width > w.MinW) { w.MinW = fr.Width; got = true; }
            if (fr.Height > want.Height + 4 && fr.Height > w.MinH) { w.MinH = fr.Height; got = true; }
            if (got) { learned = true; Log.Write($"min size {w}: {w.MinW}x{w.MinH}"); }
        }
        return learned;
    }

    RECT Visual(Workspace ws, Node leaf) => leaf.Rect.Shrink(Inner(ws.Mon ?? monitors[0]));

    // =====================================================================
    // placing windows
    // =====================================================================

    static void SetPos(IntPtr h, RECT r, bool top)
    {
        uint flags = Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS;
        if (!top) flags |= Native.SWP_NOZORDER;
        Native.SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, flags);
    }

    /// <summary>Put the window's *visible* frame exactly on <paramref name="visual"/>. No-op if already there.</summary>
    void Place(Win w, RECT visual, bool top, bool correction)
    {
        var h = w.Hwnd;
        if (w.Game || !Native.IsWindow(h) || Native.IsHungAppWindow(h)) return;
        if (Native.IsZoomed(h)) Native.ShowWindow(h, Native.SW_SHOWNOACTIVATE);
        var wr = Native.WindowRect(h);
        var fr = Native.FrameRect(h);
        var target = new RECT(
            visual.Left - (fr.Left - wr.Left),
            visual.Top - (fr.Top - wr.Top),
            visual.Right + (wr.Right - fr.Right),
            visual.Bottom + (wr.Bottom - fr.Bottom));
        w.Hidden = false;
        w.LastVisual = visual; w.HasVisual = true;
        if (wr.Same(target)) return;
        if (correction && w.HasTarget && target.Same(w.LastTarget))
        {
            if (++w.Fight > 3) return;
        }
        else if (!correction) w.Fight = 0;
        w.LastTarget = target; w.HasTarget = true;

        var monBefore = Native.MonitorFromRect(ref wr, Native.MONITOR_DEFAULTTONEAREST);
        var monAfter = Native.MonitorFromRect(ref target, Native.MONITOR_DEFAULTTONEAREST);
        SetPos(h, target, top);
        if (monBefore != monAfter) SetPos(h, target, false);
    }

    void HideTab(Win w)
    {
        if (!cfg.TaskbarPerWorkspace || w.TabRemoved) return;
        TaskbarButtons.Remove(w.Hwnd);
        w.TabRemoved = true;
    }

    static void ShowTab(Win w)
    {
        if (!w.TabRemoved) return;
        if (Native.IsWindow(w.Hwnd)) TaskbarButtons.Add(w.Hwnd);
        w.TabRemoved = false;
    }

    void Hide(Win w)
    {
        var h = w.Hwnd;
        if (!Native.IsWindow(h)) return;
        HideTab(w);
        if (w.Game)
        {
            // Minimizing makes a game rebuild its swap chain; minimize/restore several times a second
            // while you flick between workspaces (mid-load especially) can crash it. So first only send
            // it behind the other windows (what Alt-Tab does to a borderless game), and let
            // MinimizeAwayGames minimize it once you've stayed away a few seconds. Windows keeps the
            // desktop as the bottom window, so until then the game shows through gaps / empty workspaces.
            if (!w.Hidden) w.HiddenAt = Environment.TickCount64;
            w.Hidden = true;
            w.RestoreUntil = 0;
            if (Native.IsIconic(h)) return;
            if (cfg.GameMinimizeAfter == 0) { Native.ShowWindowAsync(h, Native.SW_SHOWMINNOACTIVE); return; }
            Native.SetWindowPos(h, Native.HWND_BOTTOM, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS);
            if (cfg.GameMinimizeAfter > 0) gameTimer.Start();
            return;
        }
        var wr = Native.WindowRect(h);
        if (w.Hidden && wr.Top >= hiddenY - 5) return;
        if (w.Floating && !w.Hidden) w.FloatRect = wr;
        var m = w.Ws.Mon ?? focusedMon;
        Native.SetWindowPos(h, IntPtr.Zero, m.Bounds.Left + 20, hiddenY, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS);
        w.Hidden = true;
        w.Fight = 0;
    }

    RECT FitFloat(Win w, Display m)
    {
        var r = w.FloatRect;
        if (r.Width <= 0) r = new RECT(0, 0, m.Work.Width * 6 / 10, m.Work.Height * 6 / 10);
        if (!m.Work.Contains(r.CenterX, r.CenterY))
        {
            int width = Math.Min(r.Width, m.Work.Width), height = Math.Min(r.Height, m.Work.Height);
            int x = m.Work.Left + (m.Work.Width - width) / 2, y = m.Work.Top + (m.Work.Height - height) / 2;
            r = new RECT(x, y, x + width, y + height);
        }
        return r;
    }

    /// <summary>Make the screen match the model for one workspace.</summary>
    void Apply(Workspace ws, bool correction = false)
    {
        if (!running) return;
        if (!ws.Visible)
        {
            foreach (var w in ws.Windows) Hide(w);
            SyncTopmost(ws);
            MemoryDirty();
            Changed?.Invoke();
            return;
        }
        var m = ws.Mon!;
        if (correction && LearnMinSizes(ws)) correction = false; // new layout, not a fight
        ComputeLayout(ws);
        if (ws.Root != null)
            foreach (var leaf in ws.Root.Leaves())
            {
                var w = leaf.Win!;
                if (w == ws.Fullscreen) continue;
                Place(w, Visual(ws, leaf), w.Hidden, correction);
            }
        foreach (var w in ws.Windows)
        {
            if (w.Game && w.Hidden)
            {
                w.Hidden = false;
                if (Native.IsIconic(w.Hwnd))
                {
                    // async: a busy game must not hang WinTile. Until it is back, SyncTopmost must
                    // still count it as on screen, or floats (Steam) get pinned over it.
                    w.RestoreUntil = Environment.TickCount64 + 3000;
                    Native.ShowWindowAsync(w.Hwnd, Native.SW_SHOWNOACTIVATE);
                }
                else // up from behind the other windows; FocusWs puts the focused window on top of it
                    Native.SetWindowPos(w.Hwnd, Native.HWND_TOP, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS);
                continue;
            }
            if (!w.Floating || w == ws.Fullscreen) continue;
            if (w.Hidden)
            {
                var r = FitFloat(w, m);
                w.FloatRect = r;
                SetPos(w.Hwnd, r, true);
                w.Hidden = false;
            }
        }
        if (ws.Fullscreen != null)
            Place(ws.Fullscreen, m.Work, true, correction);
        foreach (var w in ws.Windows) ShowTab(w);
        SyncTopmost(ws);
        MemoryDirty();
        Changed?.Invoke();
    }

    /// <summary>Minimize games that have been out of sight for <see cref="Config.GameMinimizeAfter"/> seconds.</summary>
    void MinimizeAwayGames()
    {
        bool waiting = false;
        long now = Environment.TickCount64;
        foreach (var w in wins.Values)
        {
            if (!w.Game || !w.Hidden || w.Ws.Visible || cfg.GameMinimizeAfter <= 0) continue;
            if (!Native.IsWindow(w.Hwnd) || Native.IsIconic(w.Hwnd)) continue;
            if (now - w.HiddenAt < cfg.GameMinimizeAfter * 1000L) { waiting = true; continue; }
            Log.Write($"game out of sight {cfg.GameMinimizeAfter}s, minimizing: {w}");
            Native.ShowWindowAsync(w.Hwnd, Native.SW_SHOWMINNOACTIVE);
        }
        if (!waiting) gameTimer.Stop();
    }

    void FlushFixes()
    {
        var list = pendingFix.ToList();
        pendingFix.Clear();
        foreach (var ws in list) Apply(ws, correction: true);
    }

    // =====================================================================
    // focus
    // =====================================================================

    void Suppress(int ms = 500) => suppressUntil = Environment.TickCount64 + ms;

    void MarkFocused(Win w)
    {
        var ws = w.Ws;
        ws.Focused = w;
        ws.Windows.Remove(w);
        ws.Windows.Insert(0, w);
        if (ws.Mon != null) focusedMon = ws.Mon;
        if (ws.Fullscreen != null && ws.Fullscreen != w && w.Tiled)
        {
            ws.Fullscreen = null;
            Apply(ws);
        }
        if (borderHwnd != w.Hwnd)
        {
            if (borderHwnd != IntPtr.Zero) Native.SetBorderColor(borderHwnd, inactiveColor);
            if (!w.Game && (activeColor != 0xFFFFFFFF || inactiveColor != 0xFFFFFFFF)) Native.SetBorderColor(w.Hwnd, activeColor);
            borderHwnd = w.Game ? IntPtr.Zero : w.Hwnd;
        }
        SyncTopmost(ws);
    }

    // =====================================================================
    // floats stay in front
    // =====================================================================
    //
    // Floating windows on a visible workspace live in Windows' always-on-top layer. A tile that gets
    // focus is then activated *underneath* them by Windows itself: nothing is ever drawn over a float
    // and pushed back afterwards, so there is no flicker. (Raising a float after the tile got focus is
    // refused by Windows for background programs, and lowering the tile afterwards shows one frame of
    // the tile on top: both flicker.)

    void SyncTopmost(Workspace ws)
    {
        var focus = ws.Focused;
        bool gameInFront = ws.Visible && focus != null && focus.Game && !focus.Hidden &&
                           (!Native.IsIconic(focus.Hwnd) || Environment.TickCount64 < focus.RestoreUntil);
        foreach (var w in ws.Windows)
        {
            bool want = w.Floating && ws.Visible && !w.Hidden && !gameInFront;
            if (want == w.PinnedTop) continue;
            SetPinned(w, want, gameInFront ? focus!.Hwnd : IntPtr.Zero);
        }
    }

    /// <summary>Put a window in / take it out of the always-on-top layer. Windows that were on top by themselves are left alone.</summary>
    static void SetPinned(Win w, bool on, IntPtr below = default)
    {
        if (w.WasTopmost || w.PinnedTop == on) return;
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER;
        Native.SetWindowPos(w.Hwnd, on ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        // leaving the layer puts it on top of the normal windows; tuck it under the game that took focus
        if (!on && below != IntPtr.Zero) Native.SetWindowPos(w.Hwnd, below, 0, 0, 0, 0, flags);
        w.PinnedTop = on;
    }

    /// <summary>WinTile's own visible, non-minimized top-level windows (settings, welcome), not the restore card.</summary>
    static List<IntPtr> OwnWindows()
    {
        var l = new List<IntPtr>();
        foreach (System.Windows.Forms.Form f in System.Windows.Forms.Application.OpenForms)
            if (f.IsHandleCreated && f.Visible && f.WindowState != System.Windows.Forms.FormWindowState.Minimized && f.TopLevel &&
                (Native.ExStyle(f.Handle) & Native.WS_EX_NOACTIVATE) == 0)
                l.Add(f.Handle);
        return l;
    }

    RECT TargetRect(Win w)
    {
        var ws = w.Ws;
        var m = ws.Mon ?? focusedMon;
        if (w.Game || ws.Fullscreen == w) return m.Work;
        if (w.Leaf != null) { ComputeLayout(ws); return Visual(ws, w.Leaf); }
        return w.Floating ? FitFloat(w, m) : Native.FrameRect(w.Hwnd);
    }

    void WarpTo(RECT r)
    {
        if (!fromKeyboard || !cfg.FocusFollowsMouse || !cfg.WarpCursor) return;
        Native.GetCursorPos(out var pt);
        if (r.Contains(pt.X, pt.Y)) return;
        Native.SetCursorPos(r.CenterX, r.CenterY);
        lastCursor = new POINT { X = r.CenterX, Y = r.CenterY };
        hoverPending = false;
        hoverRoot = IntPtr.Zero;
    }

    void FocusWin(Win w)
    {
        MarkFocused(w);
        WarpTo(TargetRect(w));
        Native.ForceForeground(w.Hwnd);
    }

    void FocusWs(Workspace ws)
    {
        var w = ws.Focused != null && ws.Windows.Contains(ws.Focused) ? ws.Focused : ws.Windows.FirstOrDefault();
        if (w != null) { FocusWin(w); return; }
        if (ws.Mon != null) { focusedMon = ws.Mon; WarpTo(ws.Mon.Work); }
        if (borderHwnd != IntPtr.Zero) { Native.SetBorderColor(borderHwnd, inactiveColor); borderHwnd = IntPtr.Zero; }
        Suppress();
        Native.ForceForeground(Native.GetShellWindow());
    }

    Win? Current()
    {
        var fg = Native.GetForegroundWindow();
        if (wins.TryGetValue(fg, out var w) && w.Ws.Visible) return w;
        var f = focusedMon.Active.Focused;
        return f != null && wins.ContainsKey(f.Hwnd) ? f : null;
    }

    bool IsUserIntent(string prevClass)
    {
        if (ShellClasses.Contains(prevClass)) return true;
        if ((Native.GetAsyncKeyState(0x12) & 0x8000) != 0) return true;
        Native.GetCursorPos(out var pt);
        var under = Native.GetAncestor(Native.WindowFromPoint(pt), Native.GA_ROOT);
        if (under != IntPtr.Zero && ShellClasses.Contains(Native.ClassOf(under))) return true;
        return false;
    }

    // =====================================================================
    // focus follows mouse
    // =====================================================================

    void HoverTick()
    {
        if (!running || !cfg.FocusFollowsMouse) return;
        Native.GetCursorPos(out var pt);
        bool moved = pt.X != lastCursor.X || pt.Y != lastCursor.Y;
        lastCursor = pt;
        if (!moved && !hoverPending) return;            // only real mouse movement changes focus
        if (dragging || Native.MouseButtonDown()) { hoverPending = false; return; }
        var root = Native.GetAncestor(Native.WindowFromPoint(pt), Native.GA_ROOT);
        if (moved && root != hoverRoot) { hoverRoot = root; hoverPending = true; return; } // settle one tick
        hoverPending = false;
        HoverFocus(root, pt);
    }

    void HoverFocus(IntPtr root, POINT pt)
    {
        if (root == IntPtr.Zero) return;
        var fg = Native.GetForegroundWindow();
        if (root == fg) return;
        if (!HoverMayLeave(fg)) return;

        if (wins.TryGetValue(root, out var w))
        {
            if (w.Ws.Visible) FocusWin(w);
            return;
        }
        if (OwnWindows().Contains(root)) { Native.ForceForeground(root); return; } // hovering settings focuses it
        // over an empty monitor's desktop: that monitor becomes the focused one
        var cls = Native.ClassOf(root);
        if (cls is "Progman" or "WorkerW")
        {
            var mon = MonitorAt(pt.X, pt.Y);
            if (mon != focusedMon && mon.Active.Windows.Count == 0) FocusWs(mon.Active);
        }
    }

    /// <summary>
    /// May hovering take focus away from the current foreground window?
    /// No for dialogs, prompts (Windows Hello, UAC-like), menus, start/alt-tab, and games.
    /// </summary>
    bool HoverMayLeave(IntPtr fg)
    {
        if (Native.MenuOpen()) return false;
        if (fg == IntPtr.Zero) return true;
        if (wins.TryGetValue(fg, out var f)) return !(f.Game && f.Ws.Visible);
        // our own windows (settings) float like any other float; only our modal dialogs keep focus
        foreach (System.Windows.Forms.Form own in System.Windows.Forms.Application.OpenForms)
            if (own.IsHandleCreated && own.Handle == fg) return !own.Modal;
        var cls = Native.ClassOf(fg);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;
        if (ShellClasses.Contains(cls) || cls is "#32770" or "Credential Dialog Xaml Host") return false;
        long style = Native.Style(fg), ex = Native.ExStyle(fg);
        bool normalAppWindow =
            (style & Native.WS_THICKFRAME) != 0 && (style & Native.WS_CAPTION) == Native.WS_CAPTION &&
            Native.GetWindow(fg, Native.GW_OWNER) == IntPtr.Zero && (ex & Native.WS_EX_TOPMOST) == 0;
        return normalAppWindow; // e.g. an admin window we can't tile: fine to leave
    }

    /// <summary>A new prompt that isn't ours to tile (Windows Hello, standalone dialogs): bring it to the front.</summary>
    void MaybeRaiseDialog(IntPtr h)
    {
        if (raisedDialogs.Contains(h)) return;
        if (!Native.IsWindowVisible(h) || Native.GetAncestor(h, Native.GA_ROOT) != h) return;
        if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return; // owned dialogs already sit above their owner
        long style = Native.Style(h), ex = Native.ExStyle(h);
        if ((style & Native.WS_CHILD) != 0 || (ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT)) != 0) return;
        var cls = Native.ClassOf(h);
        if (ShellClasses.Contains(cls) || cfg.IgnoreClasses.Contains(cls, StringComparer.OrdinalIgnoreCase)) return;
        bool prompt = cls is "#32770" or "Credential Dialog Xaml Host" ||
                      ((style & Native.WS_CAPTION) == Native.WS_CAPTION && Native.TitleOf(h).Length > 0);
        if (!prompt || Native.IsCloaked(h)) return;
        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid == SelfPid) return;
        if (raisedDialogs.Count > 500) raisedDialogs.Clear();
        raisedDialogs.Add(h);
        Log.Write($"raise prompt {cls} {h}");
        Native.ForceForeground(h);
    }

    // =====================================================================
    // events
    // =====================================================================

    void OnEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (!running || hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;
        try
        {
            switch (ev)
            {
                case Native.EVENT_OBJECT_LOCATIONCHANGE: OnLocation(hwnd); break;
                case Native.EVENT_SYSTEM_FOREGROUND: OnForeground(hwnd); break;
                case Native.EVENT_OBJECT_SHOW:
                    TryManage(hwnd);
                    if (!wins.ContainsKey(hwnd)) MaybeRaiseDialog(hwnd);
                    break;
                case Native.EVENT_OBJECT_UNCLOAKED:
                case Native.EVENT_SYSTEM_MINIMIZEEND:
                case Native.EVENT_OBJECT_NAMECHANGE:
                    TryManage(hwnd);
                    break;
                case Native.EVENT_OBJECT_HIDE:
                    if (wins.TryGetValue(hwnd, out var hw) && !hw.Game && !Native.IsWindowVisible(hwnd)) Unmanage(hw);
                    break;
                case Native.EVENT_SYSTEM_MINIMIZESTART:
                    // games minimize themselves on alt-tab and we minimize them to hide them: keep them
                    if (wins.TryGetValue(hwnd, out var mw) && !mw.Game) Unmanage(mw);
                    break;
                case Native.EVENT_OBJECT_DESTROY:
                case Native.EVENT_OBJECT_CLOAKED:
                    if (wins.TryGetValue(hwnd, out var dw)) Unmanage(dw);
                    raisedDialogs.Remove(hwnd);
                    break;
                case Native.EVENT_SYSTEM_MOVESIZESTART: OnMoveSizeStart(hwnd); break;
                case Native.EVENT_SYSTEM_MOVESIZEEND: OnMoveSizeEnd(hwnd); break;
            }
        }
        catch (Exception e) { Log.Write($"event {ev:X} error: {e}"); }
    }

    void TryManage(IntPtr h)
    {
        if (wins.ContainsKey(h)) return;
        if (!IsManageable(h, out var cls, out var proc)) return;
        var w = Manage(h, cls, proc, focusedMon.Active);
        Apply(w.Ws);
    }

    void OnForeground(IntPtr h)
    {
        string prev = lastFgClass;
        string cls = Native.ClassOf(h);
        lastFgClass = cls;

        if (!wins.TryGetValue(h, out var w))
        {
            if (IsManageable(h, out var c, out var p))
            {
                w = Manage(h, c, p, focusedMon.Active);
                Apply(w.Ws);
            }
            else
            {
                if (cls is "Progman" or "WorkerW" && Environment.TickCount64 >= suppressUntil)
                {
                    Native.GetCursorPos(out var pt);
                    focusedMon = MonitorAt(pt.X, pt.Y);
                }
                return;
            }
        }

        if (w.Ws.Visible) { MarkFocused(w); return; }

        // A window on a hidden workspace got focus.
        long now = Environment.TickCount64;
        if (now < suppressUntil || now < w.QuietUntil || !IsUserIntent(prev))
        {
            Log.Write($"blocked focus steal by {w} (prev={prev})");
            Suppress();
            Hide(w); // in case it put itself back on screen / un-minimized itself
            FocusWs(focusedMon.Active);
            return;
        }
        Log.Write($"user activated {w} on {w.Ws}");
        ShowWorkspace(w.Ws);
        FocusWin(w);
    }

    void OnLocation(IntPtr h)
    {
        if (dragging || !wins.TryGetValue(h, out var w)) return;
        if (Native.IsIconic(h)) return;

        // games switching between windowed and fullscreen
        if (!w.ForcedGame && w.Ws.Visible && w.Ws.Fullscreen != w)
        {
            if (!w.Game && LooksLikeGame(h)) { MakeGame(w); return; }
            if (w.Game && HasCaption(h) && !CoversMonitor(h)) { MakeNormal(w); return; }
        }
        if (w.Game) return;
        if (w.Floating && !w.Hidden) return;
        if (Native.IsZoomed(h)) return;
        pendingFix.Add(w.Ws);
        fixTimer.Stop();
        fixTimer.Start();
    }

    void OnMoveSizeStart(IntPtr h)
    {
        if (!wins.TryGetValue(h, out var w) || !w.Ws.Visible) return;
        dragging = true;
        dragHwnd = h;
        dragStart = Native.FrameRect(h);
    }

    void OnMoveSizeEnd(IntPtr h)
    {
        if (!dragging || h != dragHwnd) return;
        dragging = false;
        if (!wins.TryGetValue(h, out var w)) return;
        var now = Native.FrameRect(h);
        Native.GetCursorPos(out var pt);
        var mon = MonitorAt(pt.X, pt.Y);

        if (!w.Tiled)
        {
            if (w.Floating) w.FloatRect = Native.WindowRect(h);
            if (mon.Active != w.Ws) Transfer(w, mon.Active, null);
            MarkFocused(w);
            return;
        }

        bool resized = Math.Abs(now.Width - dragStart.Width) > 4 || Math.Abs(now.Height - dragStart.Height) > 4;
        if (resized)
        {
            ResizeFromDrag(w, dragStart, now);
            Apply(w.Ws);
            return;
        }

        var tws = mon.Active;
        Win? target = null;
        if (tws.Root != null)
        {
            ComputeLayout(tws);
            target = tws.Root.Leaves().Select(l => l.Win!).FirstOrDefault(x => x != w && Visual(tws, x.Leaf!).Contains(pt.X, pt.Y));
        }
        var old = w.Ws;
        if (target != null && tws == old) SwapLeaves(w.Leaf!, target.Leaf!);
        else if (tws != old) { Suppress(); Transfer(w, tws, target); }
        w.HasTarget = false;
        Apply(old);
        if (tws != old) Apply(tws);
        FocusWin(w);
    }

    void ResizeFromDrag(Win w, RECT before, RECT after)
    {
        var leaf = w.Leaf!;
        int gi = Inner(w.Ws.Mon!);
        if (Math.Abs(after.Left - before.Left) > 3) AdjustEdge(leaf, true, true, after.Left - gi);
        if (Math.Abs(after.Right - before.Right) > 3) AdjustEdge(leaf, true, false, after.Right + gi);
        if (Math.Abs(after.Top - before.Top) > 3) AdjustEdge(leaf, false, true, after.Top - gi);
        if (Math.Abs(after.Bottom - before.Bottom) > 3) AdjustEdge(leaf, false, false, after.Bottom + gi);
    }

    static void AdjustEdge(Node leaf, bool sideBySide, bool leafIsSecond, int boundary)
    {
        Node c = leaf; Node? p = leaf.Parent;
        while (p != null)
        {
            if (p.SideBySide == sideBySide && (leafIsSecond ? p.B == c : p.A == c))
            {
                double ratio = sideBySide
                    ? (boundary - p.Rect.Left) / (double)p.Rect.Width
                    : (boundary - p.Rect.Top) / (double)p.Rect.Height;
                p.Ratio = Math.Clamp(ratio, 0.1, 0.9);
                return;
            }
            c = p; p = p.Parent;
        }
    }

    // =====================================================================
    // workspaces
    // =====================================================================

    void ShowWorkspace(Workspace t)
    {
        if (t.Visible) { focusedMon = t.Mon!; return; }
        var m = t.Mon != null && monitors.Contains(t.Mon) ? t.Mon : focusedMon;
        var old = m.Active;
        Suppress();
        // get games out of the way first so they can leave exclusive fullscreen cleanly
        foreach (var g in old.Windows.Where(x => x.Game)) Hide(g);
        t.Mon = m;
        m.Active = t;
        focusedMon = m;
        Apply(t);
        Apply(old);
        Log.Write($"show {t} on {m.Device}");
    }

    void SwitchTo(int n)
    {
        if (n < 1 || n > workspaces.Length) return;
        var t = workspaces[n - 1];
        if (t == focusedMon.Active) return;
        ShowWorkspace(t);
        FocusWs(t);
    }

    /// <summary>Clicked a workspace in the taskbar bar of monitor <paramref name="hMon"/>.</summary>
    public void ClickWorkspace(IntPtr hMon, int id)
    {
        if (!running) return;
        var m = monitors.FirstOrDefault(x => x.Handle == hMon);
        if (m != null) focusedMon = m;
        SwitchTo(id);
    }

    void Cycle(int delta)
    {
        var m = focusedMon;
        var list = workspaces
            .Where(w => w == m.Active || ((w.Mon == null || w.Mon == m) && w.Windows.Count > 0))
            .OrderBy(w => w.Id).ToList();
        if (list.Count <= 1) return;
        int i = list.IndexOf(m.Active);
        var t = list[((i + delta) % list.Count + list.Count) % list.Count];
        ShowWorkspace(t);
        FocusWs(t);
    }

    void Transfer(Win w, Workspace t, Win? near)
    {
        var old = w.Ws;
        if (old == t) return;
        RemoveTiled(old, w);
        old.Windows.Remove(w);
        if (old.Fullscreen == w) old.Fullscreen = null;
        if (old.Focused == w) old.Focused = old.Windows.FirstOrDefault();
        w.Ws = t;
        if (old.Mon != null && t.Mon != null && Math.Abs(old.Mon.Scale - t.Mon.Scale) > 0.01) { w.MinW = 0; w.MinH = 0; }
        t.Windows.Insert(0, w);
        if (w.Tiled) InsertTiled(t, w, near);
        t.Focused = w;
        w.HasTarget = false;
    }

    void MoveToWorkspace(int n)
    {
        if (n < 1 || n > workspaces.Length) return;
        var w = Current();
        if (w == null) return;
        var t = workspaces[n - 1];
        var old = w.Ws;
        if (t == old) return;
        Suppress();
        Transfer(w, t, null);
        Apply(t);
        Apply(old);
        if (cfg.FollowWindowOnMove) { ShowWorkspace(t); FocusWin(w); }
        else FocusWs(old);
    }

    // =====================================================================
    // directional commands
    // =====================================================================

    static T? FindInDir<T>(RECT from, IEnumerable<(T item, RECT r)> cands, Dir d) where T : class
    {
        T? best = null; double bestScore = double.MaxValue;
        foreach (var (item, r) in cands)
        {
            int dist; int overlap; int orth;
            switch (d)
            {
                case Dir.Left:
                    if (r.CenterX >= from.CenterX || r.Right > from.Left + 10) continue;
                    dist = from.Left - r.Right; overlap = Math.Min(r.Bottom, from.Bottom) - Math.Max(r.Top, from.Top);
                    orth = Math.Abs(r.CenterY - from.CenterY); break;
                case Dir.Right:
                    if (r.CenterX <= from.CenterX || r.Left < from.Right - 10) continue;
                    dist = r.Left - from.Right; overlap = Math.Min(r.Bottom, from.Bottom) - Math.Max(r.Top, from.Top);
                    orth = Math.Abs(r.CenterY - from.CenterY); break;
                case Dir.Up:
                    if (r.CenterY >= from.CenterY || r.Bottom > from.Top + 10) continue;
                    dist = from.Top - r.Bottom; overlap = Math.Min(r.Right, from.Right) - Math.Max(r.Left, from.Left);
                    orth = Math.Abs(r.CenterX - from.CenterX); break;
                default:
                    if (r.CenterY <= from.CenterY || r.Top < from.Bottom - 10) continue;
                    dist = r.Top - from.Bottom; overlap = Math.Min(r.Right, from.Right) - Math.Max(r.Left, from.Left);
                    orth = Math.Abs(r.CenterX - from.CenterX); break;
            }
            double score = overlap > 0 ? Math.Max(dist, 0) - overlap * 0.001 : 1e6 + Math.Max(dist, 0) + orth;
            if (score < bestScore) { bestScore = score; best = item; }
        }
        return best;
    }

    Display? MonitorInDir(Display from, Dir d) =>
        FindInDir(from.Bounds, monitors.Where(m => m != from).Select(m => (m, m.Bounds)), d);

    void FocusDir(Dir d)
    {
        var ws = focusedMon.Active;
        var cur = Current();
        if (cur != null && cur.Ws == ws && !cur.Game)
        {
            var from = Native.FrameRect(cur.Hwnd);
            ComputeLayout(ws);
            var cands = ws.Windows.Where(x => x != cur && !x.Game && (ws.Fullscreen == null || !x.Floating))
                .Select(x => (x, x.Leaf != null ? Visual(ws, x.Leaf) : Native.FrameRect(x.Hwnd))).ToList();
            var best = FindInDir(from, cands, d);
            if (best != null) { FocusWin(best); return; }
        }
        var m2 = MonitorInDir(focusedMon, d);
        if (m2 == null) return;
        focusedMon = m2;
        FocusWs(m2.Active);
    }

    void MoveDir(Dir d)
    {
        var w = Current();
        if (w == null || w.Game) return;
        var ws = w.Ws;
        if (w.Floating)
        {
            var m = ws.Mon!;
            int step = (int)(m.Work.Width * 0.05);
            var r = Native.WindowRect(w.Hwnd);
            int dx = d == Dir.Left ? -step : d == Dir.Right ? step : 0;
            int dy = d == Dir.Up ? -step : d == Dir.Down ? step : 0;
            r = new RECT(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);
            w.FloatRect = r;
            SetPos(w.Hwnd, r, false);
            return;
        }
        ComputeLayout(ws);
        var from = Visual(ws, w.Leaf!);
        var nb = FindInDir(from, ws.Root!.Leaves().Where(l => l.Win != w).Select(l => (l.Win!, Visual(ws, l))), d);
        if (nb != null)
        {
            SwapLeaves(w.Leaf!, nb.Leaf!);
            if (ws.Fullscreen != null) ws.Fullscreen = null;
            Apply(ws);
            WarpTo(TargetRect(w));
            return;
        }
        var m2 = MonitorInDir(ws.Mon!, d);
        if (m2 == null) return;
        Suppress();
        Transfer(w, m2.Active, null);
        Apply(m2.Active);
        Apply(ws);
        focusedMon = m2;
        FocusWin(w);
    }

    void ResizeDir(Dir d)
    {
        var w = Current();
        if (w?.Leaf == null) return;
        bool sbs = d is Dir.Left or Dir.Right;
        double delta = d is Dir.Right or Dir.Down ? cfg.ResizeStep : -cfg.ResizeStep;
        for (var p = w.Leaf.Parent; p != null; p = p.Parent)
        {
            if (p.SideBySide != sbs) continue;
            p.Ratio = Math.Clamp(p.Ratio + delta, 0.1, 0.9);
            Apply(w.Ws);
            return;
        }
    }

    // =====================================================================
    // other commands
    // =====================================================================

    void ToggleFloat()
    {
        var w = Current();
        if (w == null || w.Game) return;
        var ws = w.Ws;
        var m = ws.Mon!;
        if (w.Floating)
        {
            w.Floating = false;
            InsertTiled(ws, w, null);
            w.HasTarget = false;
            Apply(ws);
        }
        else
        {
            RemoveTiled(ws, w);
            w.Floating = true;
            if (ws.Fullscreen == w) ws.Fullscreen = null;
            int width = m.Work.Width * 6 / 10, height = m.Work.Height * 6 / 10;
            int x = m.Work.Left + (m.Work.Width - width) / 2, y = m.Work.Top + (m.Work.Height - height) / 2;
            Place(w, new RECT(x, y, x + width, y + height), true, false);
            Apply(ws);
            w.FloatRect = w.LastTarget;
        }
    }

    void ToggleFullscreen()
    {
        var w = Current();
        if (w == null || w.Game) return;
        var ws = w.Ws;
        if (ws.Fullscreen == w)
        {
            ws.Fullscreen = null;
            if (w.Floating) SetPos(w.Hwnd, w.FloatRect, false);
        }
        else
        {
            if (w.Floating) w.FloatRect = Native.WindowRect(w.Hwnd);
            ws.Fullscreen = w;
        }
        w.HasTarget = false;
        Apply(ws);
    }

    void ToggleSplit()
    {
        var w = Current();
        var p = w?.Leaf?.Parent;
        if (p == null) return;
        p.SideBySide = !p.SideBySide;
        Apply(w!.Ws);
    }

    void Equalize()
    {
        var ws = focusedMon.Active;
        if (ws.Root == null) return;
        foreach (var n in ws.Root.All()) n.Ratio = 0.5;
        Apply(ws);
    }

    static (string file, string args) SplitCommand(string cmdline)
    {
        cmdline = Environment.ExpandEnvironmentVariables(cmdline.Trim());
        if (cmdline.Length == 0) return ("", "");
        if (cmdline[0] == '"')
        {
            int end = cmdline.IndexOf('"', 1);
            if (end < 0) return (cmdline.Trim('"'), "");
            return (cmdline[1..end], cmdline[(end + 1)..].Trim());
        }
        int sp = cmdline.IndexOf(' ');
        return sp < 0 ? (cmdline, "") : (cmdline[..sp], cmdline[(sp + 1)..].Trim());
    }

    /// <summary>Launch the configured startup apps that aren't already running. Parameters as in <see cref="ReopenLastSession"/>.</summary>
    public void RunStartupApps(List<string>? windowsStarts = null)
    {
        foreach (var s in cfg.Startup)
        {
            var (file, _) = SplitCommand(s.Exec);
            if (file.Length == 0) continue;
            var procName = Path.GetFileNameWithoutExtension(s.Process ?? file);
            if (InRestorePhase && restoring.Contains(procName + ".exe")) continue; // being reopened already
            if (procName.Length > 0 && System.Diagnostics.Process.GetProcessesByName(procName).Length > 0)
            {
                Log.Write($"startup: {procName} already running, skipped");
                continue;
            }
            if (WindowsCommand(file, windowsStarts) != null) { Log.Write($"startup: {procName} left to Windows"); leftToWindows[procName + ".exe"] = s.Exec; continue; }
            Log.Write($"startup: {s.Exec}");
            Exec(s.Exec);
        }
    }

    static void Exec(string cmdline)
    {
        var (file, args) = SplitCommand(cmdline);
        if (file.Length == 0) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args)
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            });
        }
        catch (Exception e) { Log.Write($"exec '{cmdline}' failed: {e.Message}"); }
    }

    static Dir? ParseDir(string s) => s.Trim().ToLowerInvariant() switch
    {
        "left" or "l" or "h" => Dir.Left,
        "right" or "r" => Dir.Right,
        "up" or "u" or "k" => Dir.Up,
        "down" or "d" or "j" => Dir.Down,
        _ => null,
    };

    public void Run(string action)
    {
        if (!running && !action.StartsWith("pause") && !action.StartsWith("quit") && !action.StartsWith("reload")) return;
        var parts = action.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        string cmd = parts[0].ToLowerInvariant();
        string arg = parts.Length > 1 ? parts[1].Trim() : "";
        fromKeyboard = true;
        try
        {
            switch (cmd)
            {
                case "exec": Exec(arg); break;
                case "close":
                    var w = Current();
                    if (w != null) { Suppress(); Native.PostMessage(w.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }
                    break;
                case "focus": if (ParseDir(arg) is Dir fd) FocusDir(fd); break;
                case "move": if (ParseDir(arg) is Dir md) MoveDir(md); break;
                case "resize": if (ParseDir(arg) is Dir rd) ResizeDir(rd); break;
                case "workspace":
                    if (arg == "next") Cycle(1);
                    else if (arg == "prev") Cycle(-1);
                    else if (int.TryParse(arg, out int n)) SwitchTo(n);
                    break;
                case "movetoworkspace": if (int.TryParse(arg, out int mn)) MoveToWorkspace(mn); break;
                case "float": ToggleFloat(); break;
                case "fullscreen": ToggleFullscreen(); break;
                case "togglesplit": ToggleSplit(); break;
                case "equalize": Equalize(); break;
                case "startup": RunStartupApps(); break;
                case "reload": case "pause": case "quit": case "settings": AppCommand?.Invoke(cmd); break;
                default: Log.Write($"unknown action: {action}"); break;
            }
        }
        catch (Exception e) { Log.Write($"action '{action}' error: {e}"); }
        finally { fromKeyboard = false; }
    }
}
