using System.Diagnostics;
using NightGuard.Core.Config;

namespace NightGuard.Service;

/// <summary>
/// The watchdog scheduled task (restarts the service if it is stopped), cleanup of the old
/// PowerShell version, shortcuts, and running Windows' own tools.
/// </summary>
internal static class SystemTasks
{
    public const string ServiceName = Defaults.AppName;
    private const string TaskFolder = Defaults.AppName;
    public const string WatchdogTask = "Watchdog";
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

    // ---------------------------------------------------------------- running tools
    public static (int ExitCode, string Output) Run(string exe, string arguments, int timeoutMs = 60_000)
    {
        var psi = new ProcessStartInfo(Path.IsPathRooted(exe) ? exe : Path.Combine(System32, exe), arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, (stdout.Result + stderr.Result).Trim());
    }

    // ---------------------------------------------------------------- watchdog
    /// <summary>
    /// A SYSTEM task that starts the service at boot, every minute, and the moment Windows logs that the
    /// service stopped or was killed (and puts its start type back to Automatic first, in case someone
    /// changed that). Starting a service that is already running does nothing.
    /// Registered with <see cref="TaskSddl"/>: administrators can see it and run it, but not switch it
    /// off, change it or delete it. The service also checks every minute that it's there and switched on,
    /// and puts it back if not (see <see cref="WatchdogState"/>).
    /// </summary>
    public static void EnsureWatchdog(Store store)
    {
        var sc = Path.Combine(System32, "sc.exe");
        // Service Control Manager: 7031/7034 = the service terminated unexpectedly, 7036 = it changed state
        var query = $"""
            <QueryList><Query Id="0" Path="System"><Select Path="System">*[System[Provider[@Name='Service Control Manager'] and (EventID=7031 or EventID=7034 or EventID=7036)]] and *[EventData[Data[@Name='param1']='{ServiceName}']]</Select></Query></QueryList>
            """;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Keeps the NightGuard service running. Installed by NightGuard and removed when it is uninstalled.</Description></RegistrationInfo>
              <Triggers>
                <BootTrigger><Enabled>true</Enabled></BootTrigger>
                <TimeTrigger>
                  <Repetition><Interval>PT1M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
                  <StartBoundary>2024-01-01T00:00:00</StartBoundary>
                  <Enabled>true</Enabled>
                </TimeTrigger>
                <EventTrigger>
                  <Enabled>true</Enabled>
                  <Subscription>{System.Security.SecurityElement.Escape(query)}</Subscription>
                </EventTrigger>
              </Triggers>
              <Principals><Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT2M</ExecutionTimeLimit>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author"><Exec><Command>{Path.Combine(System32, "cmd.exe")}</Command><Arguments>/d /c {sc} config {ServiceName} start= auto &amp; {sc} start {ServiceName}</Arguments></Exec></Actions>
            </Task>
            """;
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler isn't available");
            dynamic svc = Activator.CreateInstance(t)!;
            svc.Connect();
            dynamic folder;
            try { folder = svc.GetFolder("\\" + TaskFolder); }
            catch { folder = svc.GetFolder("\\").CreateFolder(TaskFolder, Type.Missing); }
            // 6 = create or update, 5 = run as a service account (SYSTEM, from the XML)
            folder.RegisterTask(WatchdogTask, xml, 6, null, null, 5, TaskSddl);
            // Deleting a task is governed by its folder, so lock the folder the same way
            try { folder.SetSecurityDescriptor(TaskSddl, 0); } catch (Exception e) { store.Log($"task folder permissions could not be set: {e.Message}"); }
        }
        catch (Exception e) { store.Log($"watchdog task could not be created: {e.Message}"); }
    }

    /// <summary>
    /// Who may do what to the watchdog task: SYSTEM everything (NightGuard itself and its uninstaller),
    /// administrators read and run it only, everyone else read it. So Disable-ScheduledTask,
    /// Unregister-ScheduledTask or the Task Scheduler window just say Access denied.
    /// </summary>
    private const string TaskSddl = "D:P(A;;FA;;;SY)(A;;FRFX;;;BA)(A;;FR;;;AU)";

    public enum TaskState { Ok, Disabled, Missing, Unknown }

    /// <summary>Is the watchdog task still there and switched on?</summary>
    public static TaskState WatchdogState()
    {
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service");
            if (t is null) return TaskState.Unknown;
            dynamic svc = Activator.CreateInstance(t)!;
            svc.Connect();
            dynamic task;
            try { task = svc.GetFolder("\\" + TaskFolder).GetTask(WatchdogTask); } catch { return TaskState.Missing; }
            return (bool)task.Enabled ? TaskState.Ok : TaskState.Disabled;
        }
        catch { return TaskState.Unknown; }
    }

    // ---------------------------------------------------------------- the service itself
    /// <summary>
    /// Who may do what to the NightGuard service. SYSTEM (that's NightGuard itself, Windows Installer
    /// and the watchdog) gets everything. Administrators can look at it and start it, but not stop it,
    /// change its settings or delete it, so "net stop NightGuard" or "sc config ... disabled" at 11:59 PM
    /// just says Access denied. Uninstalling through Windows Installer still works (it runs as SYSTEM).
    /// Signed-in users can query it, as by default.
    /// </summary>
    private const string ServiceSddl =
        "D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCLCSWRPLOCRRC;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";

    /// <summary>Applies <see cref="ServiceSddl"/> and makes sure the service starts with Windows.</summary>
    public static void ProtectService(Store store)
    {
        try
        {
            var (code, output) = Run("sc.exe", $"sdset {ServiceName} {ServiceSddl}");
            if (code != 0) store.Log($"service permissions could not be set: {output}");
        }
        catch (Exception e) { store.Log($"service permissions could not be set: {e.Message}"); }
        // If it's killed (Task Manager, taskkill), Windows starts it again after 2 seconds, every time.
        // failureflag 1: also when it stops itself with an error.
        try
        {
            Run("sc.exe", $"failure {ServiceName} reset= 86400 actions= restart/2000/restart/2000/restart/2000");
            Run("sc.exe", $"failureflag {ServiceName} 1");
        }
        catch { }
        EnsureAutoStart(store);
    }

    /// <summary>Puts the start type back to Automatic if someone changed it (registry edit, say). True if it had to.</summary>
    public static bool EnsureAutoStart(Store store)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            if (key?.GetValue("Start") is not int start || start == 2 /* automatic */) return false;
            var (code, output) = Run("sc.exe", $"config {ServiceName} start= auto");
            if (code != 0) store.Log($"service start type could not be restored: {output}");
            return code == 0;
        }
        catch (Exception e) { store.Log($"service start type could not be checked: {e.Message}"); return false; }
    }

    public static void RemoveWatchdog() => Run("schtasks.exe", $"/Delete /TN \"\\{TaskFolder}\\{WatchdogTask}\" /F");

    /// <summary>Deletes every task in a Task Scheduler folder (except <paramref name="keep"/>) and the folder if it ends up empty.</summary>
    public static void DeleteTaskFolder(string folder, string? keep = null)
    {
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service");
            if (t is null) return;
            dynamic svc = Activator.CreateInstance(t)!;
            svc.Connect();
            dynamic f;
            try { f = svc.GetFolder("\\" + folder); } catch { return; }
            var names = new List<string>();
            foreach (dynamic task in f.GetTasks(1)) names.Add((string)task.Name);
            foreach (var n in names.Where(n => !string.Equals(n, keep, StringComparison.OrdinalIgnoreCase)))
                try { f.DeleteTask(n, 0); } catch { }
            if (keep is null || !names.Contains(keep, StringComparer.OrdinalIgnoreCase))
                try { svc.GetFolder("\\").DeleteFolder(folder, 0); } catch { }
        }
        catch { }
    }

    // ---------------------------------------------------------------- shortcuts
    private static string CommonPrograms => Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
    private static string CommonDesktop => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
    public static string DesktopShortcut => Path.Combine(CommonDesktop, Defaults.AppName + ".lnk");

    private static string? ShortcutTarget(string lnk)
    {
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic s = shell.CreateShortcut(lnk);
            return (string)s.TargetPath;
        }
        catch { return null; }
    }

    /// <summary>The desktop shortcut follows the ShortcutDesktop setting. (The Start Menu one comes with the installer.)</summary>
    public static void SyncDesktopShortcut(bool wanted, string appExe)
    {
        try
        {
            if (!wanted)
            {
                if (File.Exists(DesktopShortcut) && ShortcutTarget(DesktopShortcut) is { } t && t.Contains(Defaults.AppName, StringComparison.OrdinalIgnoreCase))
                    File.Delete(DesktopShortcut);
                return;
            }
            if (File.Exists(DesktopShortcut) && string.Equals(ShortcutTarget(DesktopShortcut), appExe, StringComparison.OrdinalIgnoreCase)) return;
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic lnk = shell.CreateShortcut(DesktopShortcut);
            lnk.TargetPath = appExe;
            lnk.WorkingDirectory = Path.GetDirectoryName(appExe);
            lnk.Description = Defaults.AppName;
            lnk.IconLocation = appExe + ",0";
            lnk.Save();
        }
        catch { }
    }

    // ---------------------------------------------------------------- the PowerShell version and older tools
    private static readonly string[] OldScripts =
    [
        "common.ps1", "enforce.ps1", "session.ps1", "warn.ps1", "blocker.ps1", "tracker.ps1", "notify.ps1", "checkin.ps1",
        "install.ps1", "uninstall.ps1", "menu.ps1", "gui.ps1", "NightGuard.cmd", "TextMenu.cmd", "firewall.sig", "notify.json", "shutdown-pending.txt",
    ];

    /// <summary>
    /// Upgrading from the PowerShell version: its scheduled tasks and scripts go, its settings, code,
    /// unlock request, streak and journals stay (same files). Returns true if anything was migrated.
    /// </summary>
    public static bool MigrateOldVersions(Store store)
    {
        var migrated = false;
        if (OldScripts.Any(f => File.Exists(Path.Combine(store.Dir, f))))
        {
            DeleteTaskFolder(TaskFolder, keep: WatchdogTask);
            foreach (var f in OldScripts) Store.TryDelete(Path.Combine(store.Dir, f));
            foreach (var lnk in new[] { Path.Combine(CommonPrograms, $"{Defaults.AppName} (text menu).lnk"), Path.Combine(CommonPrograms, $"{Defaults.AppName}.lnk"), DesktopShortcut })
            {
                // Only the PowerShell version's shortcuts (they start powershell.exe)
                if (File.Exists(lnk) && ShortcutTarget(lnk)?.Contains("powershell", StringComparison.OrdinalIgnoreCase) == true) Store.TryDelete(lnk);
            }
            store.Log("upgraded from the PowerShell version: old tasks and scripts removed, settings kept");
            migrated = true;
        }

        // The later PowerShell version pinned the time zone in timezone.txt; the C# version keeps it in the settings
        var zoneFile = Path.Combine(store.Dir, "timezone.txt");
        if (File.Exists(zoneFile))
        {
            try
            {
                var id = File.ReadAllLines(zoneFile).FirstOrDefault()?.Trim();
                if (!string.IsNullOrEmpty(id) && store.ReadConfig(out _) is { TimeZone: null } zoned)
                {
                    TimeZoneInfo.FindSystemTimeZoneById(id);   // must exist
                    zoned.TimeZone = id;
                    store.WriteConfig(zoned);
                    store.Log($"pinned time zone carried over from the PowerShell version: {id}");
                }
                Store.TryDelete(zoneFile);
                migrated = true;
            }
            catch (Exception e) { store.Log($"pinned time zone could not be carried over: {e.Message}"); }
        }
        return migrated;
    }

    // ---------------------------------------------------------------- hibernate
    public static bool HibernateEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power");
            return key?.GetValue("HibernateEnabled") is int v && v == 1;
        }
        catch { return false; }
    }
}
