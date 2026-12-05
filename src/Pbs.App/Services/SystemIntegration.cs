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
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "ProxmoxBackup.exe")
        : Environment.ProcessPath!;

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
    private const string TaskName = @"Proxmox Backup Client\Notification area";

    public static bool IsEnabled() => RunSchtasks($"/Query /TN \"{TaskName}\"").ExitCode == 0;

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
              <Actions Context="Author"><Exec><Command>"{SecurityElement.Escape(Packaging.LaunchPath)}"</Command><Arguments>--tray</Arguments></Exec></Actions>
            </Task>
            """;
        string file = Path.Combine(Path.GetTempPath(), $"pbs-task-{Guid.NewGuid():N}.xml");
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        try
        {
            var (code, output) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F");
            return (code == 0, output);
        }
        finally { File.Delete(file); }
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

    public static void Initialize()
    {
        try
        {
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
