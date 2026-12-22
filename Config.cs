using System.Text.Json;

namespace WinTile;

public sealed class Config
{
    public int GapsInner { get; set; } = 5;
    public int GapsOuter { get; set; } = 10;
    public string ActiveBorder { get; set; } = "#33ccff";
    public string InactiveBorder { get; set; } = "default";
    public bool FollowWindowOnMove { get; set; } = false;
    public int Workspaces { get; set; } = 10;
    public double ResizeStep { get; set; } = 0.05;
    public bool FocusFollowsMouse { get; set; } = true;
    public bool WarpCursor { get; set; } = true;
    public bool Bar { get; set; } = true;
    /// <summary>Taskbar only shows buttons for windows on the visible workspace(s).</summary>
    public bool TaskbarPerWorkspace { get; set; } = true;
    /// <summary>At login, reopen the apps that were open at shutdown (and put them back on their workspaces).</summary>
    public bool ReopenApps { get; set; } = true;
    /// <summary>"icons" = right before the taskbar app icons, "left" = left edge + barOffset.</summary>
    public string BarPosition { get; set; } = "icons";
    public int BarOffset { get; set; } = 12;
    /// <summary>Always treated as games: never tiled, sent behind other windows when their workspace is hidden.</summary>
    public List<string> GameProcesses { get; set; } = new();
    /// <summary>
    /// Seconds after you leave a game's workspace before the game is minimized. Until then it is only sent
    /// behind the other windows, so flicking between workspaces never minimizes/restores it over and over
    /// (which can crash games). 0 = minimize right away (old behaviour), -1 = never minimize.
    /// </summary>
    public int GameMinimizeAfter { get; set; } = 3;
    /// <summary>Look for a newer release on GitHub once a day and say so from the tray.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public List<string> IgnoreClasses { get; set; } = new()
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TaskListThumbnailWnd", "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland", "ForegroundStaging", "MultitaskingViewFrame",
    };
    public List<string> IgnoreProcesses { get; set; } = new()
    {
        "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "SearchHost.exe", "SearchApp.exe",
        "LockApp.exe", "TextInputHost.exe", "ShellHost.exe", "PowerToys.PowerLauncher.exe",
    };
    public List<string> FloatClasses { get; set; } = new() { "#32770" };
    public List<string> FloatProcesses { get; set; } = new() { "Taskmgr.exe" };
    public List<string> FloatTitles { get; set; } = new() { "Picture-in-Picture", "Picture in picture" };

    /// <summary>Where windows go when they open. First matching rule wins.</summary>
    public List<WindowRule> Rules { get; set; } = new();
    /// <summary>Launched when WinTile starts with --startup (i.e. at login) and the app isn't already running.</summary>
    public List<StartupApp> Startup { get; set; } = new();

    public Dictionary<string, string> Binds { get; set; } = DefaultBinds();

    public static Dictionary<string, string> DefaultBinds()
    {
        var b = new Dictionary<string, string>
        {
            ["Win+Enter"] = "exec wt.exe",
            ["Win+W"] = "close",
            ["Win+V"] = "float",
            ["Win+F"] = "fullscreen",
            ["Win+J"] = "togglesplit",
            ["Win+Shift+Equal"] = "equalize",

            ["Win+Left"] = "focus left",
            ["Win+Right"] = "focus right",
            ["Win+Up"] = "focus up",
            ["Win+Down"] = "focus down",

            ["Win+Shift+Left"] = "move left",
            ["Win+Shift+Right"] = "move right",
            ["Win+Shift+Up"] = "move up",
            ["Win+Shift+Down"] = "move down",

            ["Win+Ctrl+Left"] = "resize left",
            ["Win+Ctrl+Right"] = "resize right",
            ["Win+Ctrl+Up"] = "resize up",
            ["Win+Ctrl+Down"] = "resize down",

            ["Win+Tab"] = "workspace next",
            ["Win+Shift+Tab"] = "workspace prev",

            ["Win+Shift+R"] = "reload",
            ["Win+Shift+P"] = "pause",
            ["Win+Shift+Escape"] = "quit",
        };
        for (int i = 1; i <= 10; i++)
        {
            string k = (i % 10).ToString();
            b[$"Win+{k}"] = $"workspace {i}";
            b[$"Win+Shift+{k}"] = $"movetoworkspace {i}";
        }
        return b;
    }

    // ---------------- file io ----------------

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "wintile");
    public static string FilePath => Path.Combine(Dir, "config.json");

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep "Win+1" readable
    };

    public static Config Load(out string? error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(Dir);
            if (!File.Exists(FilePath))
            {
                var def = new Config();
                File.WriteAllText(FilePath, JsonSerializer.Serialize(def, Json));
                return def;
            }
            var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath), Json) ?? new Config();
            cfg.Workspaces = Math.Clamp(cfg.Workspaces, 1, 20);
            cfg.ResizeStep = Math.Clamp(cfg.ResizeStep, 0.01, 0.3);
            cfg.Binds ??= DefaultBinds();
            return cfg;
        }
        catch (Exception e)
        {
            error = $"config.json error, using defaults: {e.Message}";
            Log.Write(error);
            return new Config();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, true);
    }

    public Config Clone() => JsonSerializer.Deserialize<Config>(JsonSerializer.Serialize(this, Json), Json)!;

    /// <summary>Every action the settings window offers.</summary>
    public static List<string> KnownActions()
    {
        var l = new List<string> { "exec", "close", "float", "fullscreen", "togglesplit", "equalize" };
        foreach (var verb in new[] { "focus", "move", "resize" })
            foreach (var d in new[] { "left", "right", "up", "down" }) l.Add($"{verb} {d}");
        l.Add("workspace next"); l.Add("workspace prev");
        for (int i = 1; i <= 10; i++) l.Add($"workspace {i}");
        for (int i = 1; i <= 10; i++) l.Add($"movetoworkspace {i}");
        l.AddRange(new[] { "settings", "reload", "pause", "quit", "startup" });
        return l;
    }

    static readonly string[] NamedKeys =
    {
        "Enter", "Space", "Tab", "Escape", "Backspace", "Delete", "Insert", "Home", "End", "PageUp", "PageDown",
        "Left", "Up", "Right", "Down", "Minus", "Equal", "Comma", "Period", "Slash", "Semicolon", "Quote",
        "BracketLeft", "BracketRight", "Backslash", "Grave",
    };

    public static string VkName(uint vk)
    {
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9') return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87) return $"F{vk - 0x70 + 1}";
        foreach (var n in NamedKeys) if (KeyName(n) == vk) return n;
        return "";
    }

    public static string ComboString(uint vk, uint mods)
    {
        var parts = new List<string>();
        if ((mods & ModWin) != 0) parts.Add("Win");
        if ((mods & ModCtrl) != 0) parts.Add("Ctrl");
        if ((mods & ModAlt) != 0) parts.Add("Alt");
        if ((mods & ModShift) != 0) parts.Add("Shift");
        parts.Add(VkName(vk));
        return string.Join("+", parts);
    }

    // ---------------- binds ----------------

    public const uint ModWin = 1, ModShift = 2, ModCtrl = 4, ModAlt = 8;

    public static uint BindKey(uint vk, uint mods) => (vk << 8) | mods;

    public Dictionary<uint, string> ParseBinds(List<string> errors)
    {
        var result = new Dictionary<uint, string>();
        foreach (var (combo, action) in Binds)
        {
            uint mods = 0; uint vk = 0; bool ok = true;
            foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                switch (raw.ToLowerInvariant())
                {
                    case "win": case "super": case "mod": case "meta": mods |= ModWin; break;
                    case "shift": mods |= ModShift; break;
                    case "ctrl": case "control": mods |= ModCtrl; break;
                    case "alt": mods |= ModAlt; break;
                    default:
                        var v = KeyName(raw);
                        if (v == 0 || vk != 0) ok = false; else vk = v;
                        break;
                }
            }
            if (!ok || vk == 0) { errors.Add($"bad bind: {combo}"); continue; }
            result[BindKey(vk, mods)] = action;
        }
        return result;
    }

    static uint KeyName(string s)
    {
        var k = s.ToLowerInvariant();
        if (k.Length == 1)
        {
            char c = char.ToUpperInvariant(k[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        if (k.StartsWith('f') && int.TryParse(k[1..], out int f) && f is >= 1 and <= 24) return (uint)(0x70 + f - 1);
        return k switch
        {
            "enter" or "return" => 0x0D,
            "space" => 0x20,
            "tab" => 0x09,
            "escape" or "esc" => 0x1B,
            "backspace" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "minus" or "-" => 0xBD,
            "equal" or "equals" or "plus" or "=" => 0xBB,
            "comma" or "," => 0xBC,
            "period" or "." => 0xBE,
            "slash" or "/" => 0xBF,
            "semicolon" or ";" => 0xBA,
            "quote" or "'" => 0xDE,
            "bracketleft" or "[" => 0xDB,
            "bracketright" or "]" => 0xDD,
            "backslash" or "\\" => 0xDC,
            "grave" or "backtick" or "`" => 0xC0,
            _ => 0,
        };
    }

    public static uint ParseColor(string s, uint fallback)
    {
        if (string.Equals(s, "default", StringComparison.OrdinalIgnoreCase)) return 0xFFFFFFFF;
        if (string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)) return 0xFFFFFFFE;
        s = s.TrimStart('#');
        if (s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
        {
            uint r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
            return (b << 16) | (g << 8) | r; // COLORREF
        }
        return fallback;
    }
}

public sealed class WindowRule
{
    /// <summary>Exe name, e.g. "Discord.exe" (case-insensitive, exact).</summary>
    public string? Process { get; set; }
    /// <summary>Window class, exact.</summary>
    public string? Class { get; set; }
    /// <summary>Part of the window title, e.g. "YouTube".</summary>
    public string? Title { get; set; }
    public int? Workspace { get; set; }
    /// <summary>true = always float, false = always tile.</summary>
    public bool? Float { get; set; }
}

public sealed class StartupApp
{
    /// <summary>Command line, env vars allowed: "%LOCALAPPDATA%\\Discord\\Update.exe --processStart Discord.exe".</summary>
    public string Exec { get; set; } = "";
    /// <summary>Exe to look for to skip launching when already running. Defaults to the exe in Exec.</summary>
    public string? Process { get; set; }
}

public static class Log
{
    static readonly object Lock = new();
    public static void Write(string msg)
    {
        try
        {
            lock (Lock)
            {
                var path = Path.Combine(Config.Dir, "wintile.log");
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 1_000_000) fi.Delete();
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
