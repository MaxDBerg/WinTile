using System.Security;
using System.Security.Principal;
using Microsoft.Win32;

namespace WinTile;

/// <summary>
/// Starting at sign-in. Windows starts the apps in the Run key one after another, well after the desktop
/// appears (it can take a minute), so WinTile uses a sign-in task instead: that runs right away, needs no
/// admin rights, and gets normal priority. Falls back to the Run key where tasks aren't allowed.
/// </summary>
static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    const int TASK_CREATE_OR_UPDATE = 6, TASK_LOGON_INTERACTIVE_TOKEN = 3;
    static string TaskName => $"WinTile ({Environment.UserName})"; // the task folder is shared by all users

    public static bool IsOn => TaskEnabled() || InRunKey();

    public static void Set(bool on, string exe)
    {
        if (!on) { DeleteTask(); SetRunKey(null); return; }
        // never both: each would start its own copy
        if (CreateTask(exe)) SetRunKey(null);
        else SetRunKey($"\"{exe}\" --startup");
    }

    static bool InRunKey()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("WinTile") != null;
    }

    static void SetRunKey(string? command)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (command != null) k.SetValue("WinTile", command);
        else k.DeleteValue("WinTile", false);
    }

    // ---------------- sign-in task ----------------

    static dynamic TaskFolder()
    {
        dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        svc.Connect();
        return svc.GetFolder("\\");
    }

    static bool TaskEnabled()
    {
        try { return (bool)TaskFolder().GetTask(TaskName).Enabled; }
        catch { return false; } // no such task
    }

    static void DeleteTask()
    {
        try { TaskFolder().DeleteTask(TaskName, 0); }
        catch (Exception e) when (e is FileNotFoundException) { }
        catch (Exception e) { Log.Write($"autostart: removing the sign-in task failed: {e.Message}"); }
    }

    static bool CreateTask(string exe)
    {
        try
        {
            TaskFolder().RegisterTask(TaskName, TaskXml(exe), TASK_CREATE_OR_UPDATE, null, null, TASK_LOGON_INTERACTIVE_TOKEN, null);
            return true;
        }
        catch (Exception e)
        {
            Log.Write($"autostart: no sign-in task ({e.Message}), using the Run key");
            return false;
        }
    }

    static string TaskXml(string exe)
    {
        using var id = WindowsIdentity.GetCurrent();
        var user = id.User!.Value;
        // Priority: tasks default to 7 (below normal, slow disk access), and the apps we reopen would inherit it.
        // The battery and time limit defaults would keep it from starting on a laptop, and kill it after 3 days.
        return $"""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts WinTile when you sign in.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="User"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="User"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>--startup</Arguments></Exec></Actions>
            </Task>
            """;
    }

    // ---------------- other apps ----------------

    /// <summary>Windows' own list of startup apps, each with an on/off switch.</summary>
    public const string WindowsSettingsPage = "ms-settings:startupapps";

    /// <summary>Is Windows set to reopen "restartable" apps by itself at sign-in?</summary>
    public static bool WindowsRestartsApps
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Winlogon");
            return k?.GetValue("RestartApps") is 1;
        }
    }

    /// <summary>Commands Windows itself starts at sign-in (Run keys, Startup folders), minus those turned off in Task Manager.</summary>
    public static List<string> OtherApps()
    {
        var list = new List<string>();
        void Run(RegistryKey hive, string path, string approved)
        {
            try
            {
                using var k = hive.OpenSubKey(path);
                if (k == null) return;
                foreach (var name in k.GetValueNames())
                    if (k.GetValue(name) is string cmd && !TurnedOff(hive, approved, name))
                        list.Add(Environment.ExpandEnvironmentVariables(cmd));
            }
            catch (Exception e) { Log.Write($"autostart: reading {path} failed: {e.Message}"); }
        }
        Run(Registry.CurrentUser, RunKey, "Run");
        Run(Registry.LocalMachine, RunKey, "Run");
        Run(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Run32");

        void Folder(Environment.SpecialFolder folder, RegistryKey hive)
        {
            try
            {
                var dir = Environment.GetFolderPath(folder);
                if (!Directory.Exists(dir)) return;
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
                foreach (var lnk in Directory.GetFiles(dir, "*.lnk"))
                    if (!TurnedOff(hive, "StartupFolder", Path.GetFileName(lnk)))
                        list.Add((string)shell.CreateShortcut(lnk).TargetPath);
            }
            catch (Exception e) { Log.Write($"autostart: reading {folder} failed: {e.Message}"); }
        }
        Folder(Environment.SpecialFolder.Startup, Registry.CurrentUser);
        Folder(Environment.SpecialFolder.CommonStartup, Registry.LocalMachine);
        return list;
    }

    static bool TurnedOff(RegistryKey hive, string kind, string name)
    {
        using var k = hive.OpenSubKey($@"{ApprovedKey}\{kind}");
        return k?.GetValue(name) is byte[] { Length: > 0 } b && (b[0] & 1) != 0; // odd = disabled
    }
}
