using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Pbs.App.Services;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Logging;

namespace Pbs.App;

public partial class App : Application
{
    private TrayIcon? _tray;
    private bool _exiting, _creatingWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            CrashLog.Write("UI", e.Exception);
            e.Handled = true;
            MainWindow?.ShowError("Unexpected error", e.Exception.Message);
        };
        SafeSynchronizationContext.Unhandled = ex => MainWindow?.ShowError("Unexpected error", ex.Message);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("Fatal", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("Task", e.Exception);
            e.SetObserved();
        };
    }

    public static new App Current => (App)Application.Current;
    public MainWindow? MainWindow { get; private set; }
    public ServiceMonitor Monitor { get; private set; } = null!;
    public Updater Updates { get; private set; } = null!;
    public DispatcherQueue Dispatcher { get; private set; } = null!;
    public static string IconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

    /// <summary>The configuration as last loaded or saved by the app.</summary>
    public AppConfig Config { get; private set; } = new();
    public string? ConfigError { get; private set; }

    public void ReloadConfig()
    {
        try
        {
            Config = ConfigStore.Load();
            ConfigError = null;
        }
        catch (Exception ex)
        {
            ConfigError = ex.Message;
        }
    }

    /// <summary>
    /// Starts a backup now. All backups run in the service (it reads every file as SYSTEM, uses
    /// Volume Shadow Copy and keeps going when the app closes); if it is not installed or not
    /// running, the user is asked whether to install or start it first. Returns true if the backup started.
    /// </summary>
    public async Task<bool> RunJobAsync(Guid jobId)
    {
        var state = await Task.Run(ServiceControl.Query);
        if (state != ServiceState.Running)
        {
            ShowMainWindow();   // the question needs the window, also when started from the tray menu
            if (!await EnsureServiceRunningAsync(state)) return false;
        }

        string? error = await Monitor.RunAsync(jobId);
        if (error is null)
        {
            MainWindow?.Navigate("home");   // the running backup and its progress are shown there
            return true;
        }
        if (MainWindow?.AppWindow.IsVisible == true) await Helpers.Ui.MessageAsync("Backup could not start", error);
        else Notifications.Show("Backup could not start", error);
        return false;
    }

    /// <summary>Asks to install or start the backup service and waits until it answers. Returns true when it runs.</summary>
    public async Task<bool> EnsureServiceRunningAsync(ServiceState state)
    {
        const string why = "Backups run in the Parachute service, also the ones you start yourself: " +
                           "it can read every file, uses Volume Shadow Copy for open files, and keeps going when you close this window or sign out.";
        if (state == ServiceState.NotInstalled)
        {
            // Windows registers the service when the Parachute package is installed by an administrator.
            await Helpers.Ui.MessageAsync("The backup service is not registered",
                $"{why}\n\nWindows installs the service together with the Parachute package, but only when the package is installed " +
                "by an administrator. Install the package again from an administrator PowerShell (Add-AppxPackage).");
            return false;
        }
        if (state is not ServiceState.Starting)
        {
            if (!Elevation.IsElevated)
            {
                await Helpers.Ui.MessageAsync("The backup service is not running", $"{why}\n\nStart Parachute as administrator to start it.");
                return false;
            }
            if (!await Helpers.Ui.ConfirmAsync("Start the backup service?",
                    $"{why}\n\nThe service is installed but stopped. Start it now?", "Start service"))
                return false;

            MainWindow?.ShowInfo(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational, "", "Starting the backup service…");
            try { await ServiceControl.StartAsync(); }
            catch (Exception ex)
            {
                await Helpers.Ui.MessageAsync("The service could not be started", ex.Message);
                return false;
            }
        }

        // The service needs a moment before it accepts requests.
        for (int i = 0; i < 40; i++)
        {
            if ((await Pbs.Core.Ipc.ServiceClient.StatusAsync()).Ok)
            {
                await Monitor.PollAsync();
                MainWindow?.ShowInfo(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success, "", "The backup service is running.");
                return true;
            }
            await Task.Delay(500);
        }
        await Helpers.Ui.MessageAsync("The service does not respond",
            "The backup service was started but does not answer. Check Event Viewer (Windows Logs > Application, source Parachute).");
        return false;
    }

    public async Task SaveConfigAsync()
    {
        ConfigStore.Save(Config);
        await ServiceMonitor.NotifyConfigChangedAsync();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Dispatcher = DispatcherQueue.GetForCurrentThread();
        if (Elevation.IsElevated)
        {
            try { AppPaths.EnsureDataDirectory(); } catch (Exception) { }
            _ = Task.Run(() => { try { SignInTask.RefreshCommand(); } catch (Exception) { } });
        }
        ReloadConfig();
        Notifications.Initialize(clicked: () => Dispatcher.TryEnqueue(ShowMainWindow));

        Monitor = new ServiceMonitor(Dispatcher);
        Monitor.Changed += (_, _) => UpdateTray();
        Monitor.RunFinished += (_, e) => NotifyRunFinished(e.Job, e.Outcome, e.Error);
        Monitor.StorageLow += (_, e) =>
        {
            if (Config.Settings.NotifyOnFailure) Notifications.Show("The backup server is running out of space", $"{e.Warning} Job “{e.Job}”.");
        };
        Monitor.Start();
        Updates = new Updater(this);

        if (!Program.SideBySide)
        {
            _tray = new TrayIcon(IconPath)
            {
                JobsProvider = () => Config.Jobs.Select(j => (j.Id, j.Name, j.Enabled)).ToList(),
            };
            _tray.OpenRequested += ShowMainWindow;
            _tray.ExitRequested += Exit;
            _tray.RunJobRequested += async id => await RunJobAsync(id);
        }

        AppInstance.GetCurrent().Activated += (_, _) => Dispatcher.TryEnqueue(ShowMainWindow);

        if (!Program.StartInTray) ShowMainWindow();
    }

    public void ShowMainWindow()
    {
        if (MainWindow is null)
        {
            // Windows can deliver another click on the tray icon while the window is being created, which would create a second one.
            if (_creatingWindow) return;
            _creatingWindow = true;
            MainWindow window;
            try { window = new MainWindow(); }
            finally { _creatingWindow = false; }
            MainWindow = window;
            window.Closed += (_, e) =>
            {
                window.SavePlacement();
                if (!_exiting && _tray is not null && Config.Settings.CloseToNotificationArea)
                {
                    // Standard background-app behaviour: closing the window keeps the app in the tray.
                    e.Handled = true;
                    window.AppWindow.Hide();
                    Monitor.SetFast(false);
                    ShowTrayHintOnce();
                    return;
                }
                if (!_exiting) Exit();
            };
        }
        bool wasHidden = !MainWindow.AppWindow.IsVisible;
        bool first = wasHidden && !_shownOnce;
        MainWindow.AppWindow.Show();
        MainWindow.Activate();
        if (first)
        {
            _shownOnce = true;
            MainWindow.ApplyStartupState();
        }
        MainWindow.BringToFront();
        _ = Updates.ShowWhatsNewOnceAsync();
        if (wasHidden) MainWindow.ScheduleDonatePrompt();   // each time the window opens, like a page load
        Monitor.SetFast(true);
    }

    private bool _shownOnce;

    /// <summary>The first time the window is closed to the notification area, say so (once per user).</summary>
    private static void ShowTrayHintOnce()
    {
        string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Parachute", "tray-hint-shown");
        if (File.Exists(marker)) return;
        Notifications.Show("Parachute is still running",
            "It stays in the notification area to show backup progress. To quit, right-click its icon and choose Exit. You can change this in Settings.");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, "");
        }
        catch (Exception) { }
    }

    public new void Exit()
    {
        _exiting = true;
        if (MainWindow?.AppWindow.IsVisible == true) MainWindow.SavePlacement();
        _tray?.Dispose();
        _tray = null;
        Notifications.Shutdown();
        MainWindow?.Close();
        base.Exit();
    }

    private void UpdateTray()
    {
        if (_tray is null) return;
        string text = Monitor.State switch
        {
            ServiceState.NotInstalled => "Parachute – service not installed",
            ServiceState.Stopped => "Parachute – service stopped",
            _ when Monitor.Status?.Active is { } run => run.Progress.Fraction is { } f
                ? run.Progress.TimeFraction is null ? $"Backing up {run.JobName} – {f:P0}" : $"Verifying {run.JobName} – {f:P0} (estimate)"
                : $"Backing up {run.JobName} – {Format.Bytes(run.Progress.BytesRead)}",
            _ => "Parachute – idle",
        };
        _tray.SetTooltip(text);
    }

    private void NotifyRunFinished(string job, RunOutcome outcome, string? error)
    {
        var s = Config.Settings;
        switch (outcome)
        {
            case RunOutcome.Success when s.NotifyOnSuccess:
                Notifications.Show($"Backup “{job}” completed", "All files were backed up.");
                break;
            case RunOutcome.Warning when s.NotifyOnFailure || s.NotifyOnSuccess:
                Notifications.Show($"Backup “{job}” completed with warnings", "Some files could not be read. See Activity for details.");
                break;
            case RunOutcome.Failed when s.NotifyOnFailure:
                Notifications.Show($"Backup “{job}” failed", error ?? "See Activity for details.");
                break;
        }
    }
}
