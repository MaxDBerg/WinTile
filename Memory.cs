using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinTile;

/// <summary>
/// Remembers, per app, which workspace its windows live on — across reboots —
/// and how to start the app again. Learned automatically; nothing to configure.
/// </summary>
public sealed class AppMemory
{
    public Dictionary<string, AppEntry> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public sealed class AppEntry
    {
        /// <summary>Workspace of the app's 1st, 2nd, ... window.</summary>
        public List<int> Workspaces { get; set; } = new();
        public List<bool> Floating { get; set; } = new();
        /// <summary>Command line to start the app, null if it shouldn't be relaunched.</summary>
        public string? Launch { get; set; }
        /// <summary>Had a window open at the last save (i.e. when you shut down).</summary>
        public bool Open { get; set; }
        public DateTime LastSeenUtc { get; set; }
        /// <summary>We already told the user that Windows starts this app too.</summary>
        public bool OverlapHinted { get; set; }
    }

    static string FilePath => Path.Combine(Config.Dir, "memory.json");
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AppMemory Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var m = JsonSerializer.Deserialize<AppMemory>(File.ReadAllText(FilePath), Json);
                if (m != null)
                {
                    m.Apps = new Dictionary<string, AppEntry>(m.Apps, StringComparer.OrdinalIgnoreCase);
                    return m;
                }
            }
        }
        catch (Exception e) { Log.Write($"memory load failed: {e.Message}"); }
        return new AppMemory();
    }

    public void Save()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-90);
            foreach (var k in Apps.Where(a => a.Value.LastSeenUtc < cutoff).Select(a => a.Key).ToList()) Apps.Remove(k);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e) { Log.Write($"memory save failed: {e.Message}"); }
    }

    // ------------------------------------------------------------------
    // working out how to start an app again from one of its windows
    // ------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);

    static Dictionary<uint, uint> ParentMap()
    {
        var map = new Dictionary<uint, uint>();
        var snap = CreateToolhelp32Snapshot(0x2, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref e))
                do map[e.th32ProcessID] = e.th32ParentProcessID; while (Process32NextW(snap, ref e));
        }
        finally { Native.CloseHandle(snap); }
        return map;
    }

    static string FullPath(uint pid)
    {
        var h = Native.OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new System.Text.StringBuilder(1024); int size = sb.Capacity;
            return Native.QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
        }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>
    /// The command that starts the app owning <paramref name="hwnd"/>, or null for things
    /// we shouldn't relaunch (Windows/system apps, Store apps).
    /// Walks up to the app's main process (steamwebhelper.exe -> steam.exe).
    /// </summary>
    public static string? LaunchCommand(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        var path = FullPath(pid);
        if (path.Length == 0) return null;

        var parents = ParentMap();
        for (int i = 0; i < 5 && parents.TryGetValue(pid, out uint ppid) && ppid != 0; i++)
        {
            var pp = FullPath(ppid);
            if (pp.Length == 0) break;
            var dir = Path.GetDirectoryName(path) ?? "";
            var pdir = Path.GetDirectoryName(pp) ?? "";
            // same app if the parent lives in the same folder or a folder above it
            if (pdir.Length == 0 || !dir.StartsWith(pdir, StringComparison.OrdinalIgnoreCase)) break;
            if (Path.GetFileName(pp).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) break;
            path = pp; pid = ppid;
        }

        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return null;
        if (path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return null;

        // Squirrel apps (Discord, Slack, ...) live in a versioned app-x.y.z folder that changes on update
        var folder = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
        var root = Path.GetDirectoryName(Path.GetDirectoryName(path) ?? "");
        if (folder.StartsWith("app-", StringComparison.OrdinalIgnoreCase) && root != null && File.Exists(Path.Combine(root, "Update.exe")))
            return $"\"{Path.Combine(root, "Update.exe")}\" --processStart {Path.GetFileName(path)}";

        return $"\"{path}\"";
    }
}
