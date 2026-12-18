using System.Text.Json;

namespace WinTile;

/// <summary>Which workspace every window was on, so quitting/pausing/updating WinTile keeps your layout.</summary>
public sealed class SavedState
{
    public DateTime SavedUtc { get; set; }
    /// <summary>workspace id -> monitor device name</summary>
    public Dictionary<int, string> WorkspaceMonitor { get; set; } = new();
    /// <summary>monitor device name -> visible workspace id</summary>
    public Dictionary<string, int> Active { get; set; } = new();
    public List<SavedWindow> Windows { get; set; } = new();

    static string FilePath => Path.Combine(Config.Dir, "state.json");

    public void Save()
    {
        try
        {
            SavedUtc = DateTime.UtcNow;
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception e) { Log.Write($"state save failed: {e.Message}"); }
    }

    /// <summary>Loads and deletes the saved state. Ignores state from before the last boot.</summary>
    public static SavedState? Take()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var s = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(FilePath));
            File.Delete(FilePath);
            var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            if (s == null || s.SavedUtc < boot) return null; // window handles from a previous boot mean nothing
            return s;
        }
        catch (Exception e) { Log.Write($"state load failed: {e.Message}"); return null; }
    }
}

public sealed class SavedWindow
{
    public long Hwnd { get; set; }
    public string Process { get; set; } = "";
    public int Workspace { get; set; }
    public bool Floating { get; set; }
}
