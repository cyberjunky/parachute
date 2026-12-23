using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Pbs.Core.Config;

namespace Pbs.App.Services;

/// <summary>
/// Parachute is installed as an MSIX package: Windows installs and removes the service with the app, and the app is
/// started through its command alias so it keeps the package identity. Development builds run unpackaged.
/// </summary>
public static partial class Packaging
{
    private const int AppModelErrorNoPackage = 15700;

    public static bool IsPackaged { get; } = GetPackageFullName();

    /// <summary>The path to start the app with: the package's execution alias, or the exe itself.</summary>
    public static string LaunchPath => IsPackaged
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "Parachute.exe")
        : Environment.ProcessPath!;

    /// <summary>
    /// The exe in the package's install folder (under WindowsApps, writable only by the system), or null when this
    /// is not a package install. The sign-in task starts this file: it runs elevated without a prompt, so it must
    /// not point at the execution alias, which lives in the user's own (writable) profile.
    /// </summary>
    public static string? InstalledExePath
    {
        get
        {
            if (IsPackaged) return Path.Combine(Windows.ApplicationModel.Package.Current.InstalledPath, "Parachute.exe");
            string exe = Environment.ProcessPath!;   // started by the sign-in task: same file, without package identity
            return exe.Contains(@"\WindowsApps\Parachute_", StringComparison.OrdinalIgnoreCase) ? exe : null;
        }
    }

    private static bool GetPackageFullName()
    {
        uint length = 0;
        return GetCurrentPackageFullName(ref length, IntPtr.Zero) != AppModelErrorNoPackage;
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    private static partial int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);
}

public static class Elevation
{
    public static bool IsElevated { get; } =
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>Starts this exe again through UAC. Returns false if the user declined.</summary>
    public static bool RelaunchElevated(string[] args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Packaging.LaunchPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)),
            });
            return true;
        }
        catch (Win32Exception) { return false; }   // ERROR_CANCELLED
    }
}

public enum ServiceState { NotInstalled, Stopped, Starting, Running, Stopping, Unknown }

/// <summary>Controls the backup service (installed by Windows with the package) through the Service Control Manager.</summary>
public static class ServiceControl
{
    public static ServiceState Query()
    {
        try
        {
            using var sc = new ServiceController(AppPaths.ServiceName);
            return sc.Status switch
            {
                ServiceControllerStatus.Running => ServiceState.Running,
                ServiceControllerStatus.Stopped => ServiceState.Stopped,
                ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending => ServiceState.Starting,
                ServiceControllerStatus.StopPending or ServiceControllerStatus.PausePending => ServiceState.Stopping,
                _ => ServiceState.Unknown,
            };
        }
        catch (InvalidOperationException) { return ServiceState.NotInstalled; }
    }

    public static Task StartAsync() => Task.Run(() =>
    {
        using var sc = new ServiceController(AppPaths.ServiceName);
        if (sc.Status != ServiceControllerStatus.Running) sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    });

    public static Task StopAsync() => Task.Run(() =>
    {
        using var sc = new ServiceController(AppPaths.ServiceName);
        if (sc.Status != ServiceControllerStatus.Stopped) sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
    });
}

/// <summary>
/// "Start in the notification area when I sign in": a per-user Task Scheduler task with highest
/// privileges, so the elevated app starts at sign-in without a UAC prompt.
/// </summary>
public static class SignInTask
{
    private const string TaskName = @"Parachute\Notification area";

    public static bool IsEnabled() => RunSchtasks($"/Query /TN \"{TaskName}\"").ExitCode == 0;

    /// <summary>What the task starts: the exe in the admin-only install folder (never the per-user alias).</summary>
    private static string Command => Packaging.InstalledExePath ?? Environment.ProcessPath!;

    /// <summary>
    /// A package update installs into a new folder, and tasks made by earlier versions start the per-user alias:
    /// point an existing task at the current install folder. Needs elevation; does nothing otherwise.
    /// </summary>
    public static void RefreshCommand()
    {
        if (!Elevation.IsElevated || Packaging.InstalledExePath is not { } exe) return;
        var (code, xml) = RunSchtasks($"/Query /TN \"{TaskName}\" /XML");
        if (code != 0) return;
        try
        {
            var command = System.Xml.Linq.XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Command");
            if (command is not null && string.Equals(command.Value.Trim('"'), exe, StringComparison.OrdinalIgnoreCase)) return;
        }
        catch (System.Xml.XmlException) { }
        Enable();
    }

    public static (bool Ok, string Output) Enable()
    {
        string user = WindowsIdentity.GetCurrent().Name;
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Shows Parachute (Proxmox Backup Client) in the notification area.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{SecurityElement.Escape(user)}</UserId><Delay>PT15S</Delay></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>"{SecurityElement.Escape(Command)}"</Command><Arguments>--tray</Arguments></Exec></Actions>
            </Task>
            """;
        // Not in the temp folder: programs without administrator rights could replace the file there before it is
        // read, and the task runs with those rights. Only administrators can write to the data folder.
        string file = Path.Combine(AppPaths.DataDirectory, $"task-{Guid.NewGuid():N}.xml");
        try
        {
            AppPaths.EnsureDataDirectory();
            File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
            var (code, output) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F");
            return (code == 0, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (false, ex.Message); }
        finally { try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    public static (bool Ok, string Output) Disable()
    {
        var (code, output) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        return (code == 0, output);
    }

    private static (int ExitCode, string Output) RunSchtasks(string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output.Trim());
    }
}

public static class Notifications
{
    private static bool _registered;

    public static void Initialize(Action clicked)
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, _) => clicked();
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception) { _registered = false; }
    }

    public static void Show(string title, string message)
    {
        if (!_registered) return;
        try
        {
            var notification = new AppNotificationBuilder().AddText(title).AddText(message).BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }
        catch (Exception) { }
    }

    public static void Shutdown()
    {
        if (_registered) try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
    }
}

public static class Shell
{
    /// <summary>
    /// Opens the logs folder or a log in Explorer / the default editor. Those run without elevation, so this
    /// account first gets read-only access to the logs (the rest of the data folder stays admin-only).
    /// </summary>
    public static void OpenLog(string path)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDirectory);
            if (Elevation.IsElevated && WindowsIdentity.GetCurrent().User is { } me)
                DataFolderSecurity.GrantRead(AppPaths.LogsDirectory, me);
        }
        catch (Exception) { }
        if (Directory.Exists(path)) OpenFolder(path);
        else Open(path);
    }

    /// <summary>
    /// Opens a folder in Explorer. A plain shell "open" of a folder from an elevated process can silently do
    /// nothing; explorer.exe hands the folder to the user's own (unelevated) Explorer instead.
    /// </summary>
    public static void OpenFolder(string folder)
    {
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{folder}\"")); }
        catch (Exception) { }
    }

    /// <summary>
    /// Starts a program through the user's own Explorer, so it is no part of this (packaged) app: Windows closes
    /// the app and everything it started when Setup updates it. The program asks for administrator rights itself.
    /// </summary>
    public static void StartDetached(string exe)
    {
        // Explorer runs without elevation and cannot read the data folder otherwise.
        if (Elevation.IsElevated && WindowsIdentity.GetCurrent().User is { } me)
            DataFolderSecurity.GrantRead(Path.GetDirectoryName(exe)!, me);
        OpenFolder(exe);
    }

    public static void Open(string pathOrUrl)
    {
        try { Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    public static void ShowInExplorer(string file)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true }); }
        catch (Exception) { }
    }
}
