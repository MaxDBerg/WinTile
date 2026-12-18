using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace WinTile;

/// <summary>Per-user install: no admin rights, no external installer.</summary>
public static class Installer
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinTile";

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "WinTile");
    public static string InstalledExe => Path.Combine(Dir, "WinTile.exe");
    static string ShortcutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "WinTile.lnk");
    static string WelcomeMarker => Path.Combine(Config.Dir, "welcome-done");

    public static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0);

    public static bool IsInstalled => File.Exists(InstalledExe);

    public static bool IsInstalledCopy =>
        string.Equals(Path.GetFullPath(Environment.ProcessPath ?? ""), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    public static Version? InstalledVersion
    {
        get
        {
            try
            {
                if (!IsInstalled) return null;
                var v = FileVersionInfo.GetVersionInfo(InstalledExe).FileVersion;
                return v != null && Version.TryParse(v, out var ver) ? ver : null;
            }
            catch { return null; }
        }
    }

    /// <summary>Show the welcome/install screen for this launch?</summary>
    public static bool ShouldWelcome()
    {
        if (IsInstalledCopy) return false;
        if (IsInstalled && InstalledVersion is Version iv && CurrentVersion > iv) return true; // offer update
        return !File.Exists(WelcomeMarker);
    }

    public static void MarkWelcomed()
    {
        try { Directory.CreateDirectory(Config.Dir); File.WriteAllText(WelcomeMarker, CurrentVersion.ToString()); } catch { }
    }

    // ---------------- autostart ----------------

    public static bool IsAutostart
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("WinTile") != null;
        }
    }

    public static void SetAutostart(bool on, string? exe = null)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("WinTile", $"\"{exe ?? Environment.ProcessPath}\" --startup");
        else k.DeleteValue("WinTile", false);
    }

    // ---------------- install / uninstall ----------------

    /// <summary>Ask a running WinTile to quit (it puts every window back first) and wait for it.</summary>
    public static void StopRunningInstance()
    {
        if (!Ipc.IsRunning) return;
        Ipc.Send("quit");
        var self = Environment.ProcessId;
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            if (!Process.GetProcessesByName("WinTile").Any(p => p.Id != self)) return;
            Thread.Sleep(200);
        }
    }

    public static bool Install(bool autostart, out string error)
    {
        error = "";
        try
        {
            StopRunningInstance();
            Directory.CreateDirectory(Dir);
            Exception? last = null;
            for (int i = 0; i < 20; i++)
            {
                try { File.Copy(Environment.ProcessPath!, InstalledExe, true); last = null; break; }
                catch (IOException e) { last = e; Thread.Sleep(250); }
            }
            if (last != null) throw last;

            CreateShortcut(ShortcutPath, InstalledExe);
            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "WinTile");
                k.SetValue("DisplayVersion", CurrentVersion.ToString(3));
                k.SetValue("Publisher", "WinTile");
                k.SetValue("DisplayIcon", InstalledExe);
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
            }
            SetAutostart(autostart, InstalledExe);
            MarkWelcomed();
            Log.Write($"installed {CurrentVersion} to {Dir}");
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            Log.Write($"install failed: {e}");
            return false;
        }
    }

    public static void Uninstall(bool removeSettings)
    {
        StopRunningInstance();
        try { SetAutostart(false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        try { if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath); } catch { }
        if (removeSettings)
            try { Directory.Delete(Config.Dir, true); } catch { }
        // an exe can't delete itself: let cmd do it once we've exited
        if (Directory.Exists(Dir))
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{Dir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
    }

    static void CreateShortcut(string lnkPath, string target)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell");
        if (t == null) return;
        dynamic shell = Activator.CreateInstance(t)!;
        dynamic lnk = shell.CreateShortcut(lnkPath);
        lnk.TargetPath = target;
        lnk.WorkingDirectory = Path.GetDirectoryName(target);
        lnk.IconLocation = target + ",0";
        lnk.Description = "WinTile — tiling window manager";
        lnk.Save();
    }
}
