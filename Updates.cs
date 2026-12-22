using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace WinTile;

/// <summary>
/// Asks GitHub once a day whether a newer release exists. Only tells you (tray balloon + menu item):
/// never downloads or installs anything by itself.
/// </summary>
sealed class UpdateChecker : IDisposable
{
    const string Api = "https://api.github.com/repos/MaxDBerg/WinTile/releases/latest";
    public const string ReleasesPage = "https://github.com/MaxDBerg/WinTile/releases/latest";
    static readonly TimeSpan Every = TimeSpan.FromHours(24);
    static string StateFile => Path.Combine(Config.Dir, "update-check");

    readonly Func<bool> enabled;
    readonly Action<Version, string, bool> found;
    readonly System.Windows.Forms.Timer timer = new();
    bool busy;

    /// <param name="enabled">Read at every check, so turning it off in Settings takes effect at once.</param>
    /// <param name="found">Called on the UI thread with a newer version, its release page, and whether
    /// to announce it (only the first time that version is seen: no daily nagging).</param>
    public UpdateChecker(Func<bool> enabled, Action<Version, string, bool> found)
    {
        this.enabled = enabled;
        this.found = found;
        // first look a minute after start (not during login, when everything is busy), then hourly to see if a day passed
        timer.Interval = 60_000;
        timer.Tick += async (_, _) => { timer.Interval = 3_600_000; await CheckIfDue(); };
        timer.Start();
    }

    async Task CheckIfDue()
    {
        if (busy || !enabled()) return;
        var (last, notified) = ReadState();
        if (DateTime.UtcNow - last < Every)
        {
            // already looked today; still show what we found last time (menu item), without a new balloon
            if (notified != null && notified > Installer.CurrentVersion) found(notified, ReleasesPage, false);
            return;
        }
        busy = true;
        try
        {
            var (version, url) = await Latest();
            WriteState(DateTime.UtcNow, version);
            if (version > Installer.CurrentVersion)
            {
                Log.Write($"update available: {version.ToString(3)} (running {Installer.CurrentVersion.ToString(3)})");
                found(version, url, version != notified);
            }
        }
        catch (Exception e) { Log.Write($"update check failed: {e.Message}"); }
        finally { busy = false; }
    }

    static async Task<(Version, string)> Latest()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WinTile", Installer.CurrentVersion.ToString(3)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var doc = JsonDocument.Parse(await http.GetStringAsync(Api));
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        var url = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() ?? ReleasesPage : ReleasesPage;
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v)) throw new FormatException($"odd release tag '{tag}'");
        return (Normalize(v), url.StartsWith("https://github.com/") ? url : ReleasesPage);
    }

    /// <summary>"1.0.6" parses with Revision -1, the exe's own version has 0: compare like with like.</summary>
    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    static (DateTime last, Version? latest) ReadState()
    {
        try
        {
            var parts = File.ReadAllText(StateFile).Split('|');
            var last = DateTime.Parse(parts[0], null, System.Globalization.DateTimeStyles.RoundtripKind);
            return (last, parts.Length > 1 && Version.TryParse(parts[1], out var v) ? Normalize(v) : null);
        }
        catch { return (DateTime.MinValue, null); }
    }

    static void WriteState(DateTime when, Version latest)
    {
        try { Directory.CreateDirectory(Config.Dir); File.WriteAllText(StateFile, $"{when:O}|{latest}"); } catch { }
    }

    public static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"open {url} failed: {e.Message}"); }
    }

    public void Dispose() { timer.Stop(); timer.Dispose(); }
}
