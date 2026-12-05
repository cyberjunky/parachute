using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Pbs.App.Services;

namespace Pbs.App;

public static class Program
{
    /// <summary>Started from the sign-in task: stay in the notification area.</summary>
    public static bool StartInTray { get; private set; }

    /// <summary>Debug builds only (--side-by-side): no single-instance redirect and no notification-area icon.</summary>
    public static bool SideBySide { get; private set; }

    /// <summary>Debug builds only (--demo &lt;folder&gt;): made-up jobs, servers and history, for screenshots.</summary>
    public static string? DemoDirectory { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        StartInTray = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);

        // Configuration, secrets and restores need administrator rights. Re-launch through UAC once;
        // the sign-in task starts the app with highest privileges, so it does not prompt every time.
        if (!Elevation.IsElevated && !args.Contains("--no-elevate", StringComparer.OrdinalIgnoreCase))
            return Elevation.RelaunchElevated(args) ? 0 : 1;

#if DEBUG
        // Development only: run next to an installed instance without being redirected to it.
        SideBySide = args.Contains("--side-by-side", StringComparer.OrdinalIgnoreCase);
        int demo = Array.FindIndex(args, a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase));
        if (demo >= 0 && demo + 1 < args.Length)
        {
            DemoDirectory = args[demo + 1];
            SideBySide = true;
            DemoMode.Prepare(DemoDirectory);
        }
        string key = SideBySide ? $"Parachute.App.{Environment.ProcessId}" : "Parachute.App";
#else
        const string key = "Parachute.App";
#endif
        var instance = AppInstance.FindOrRegisterForKey(key);
        if (!instance.IsCurrent)
        {
            // Bring the running instance to the front instead of starting a second one.
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            Task.Run(() => instance.RedirectActivationToAsync(activation).AsTask()).Wait();
            return 0;
        }

        Application.Start(p =>
        {
            // Exceptions from async event handlers are reported instead of ending the process.
            SynchronizationContext.SetSynchronizationContext(new SafeSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        return 0;
    }
}
