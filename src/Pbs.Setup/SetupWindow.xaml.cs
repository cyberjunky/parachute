using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Pbs.Setup;

/// <summary>One window: what will happen, how far it is, and one button for the next step.</summary>
public partial class SetupWindow : Window
{
    private readonly CancellationTokenSource _cts = new();
    private readonly bool _dark = UsesDarkMode();
    private Func<Task>? _next;
    private Release? _release;
    private bool _installing;

    public SetupWindow()
    {
        InitializeComponent();
        ApplyColors();
        ShowStep("Parachute", "Proxmox Backup Client for Windows", null, null);
        Loaded += async (_, _) => await RunAsync(CheckAsync);
    }

    private void ShowStep(string heading, string body, string? action, Func<Task>? next, string close = "Cancel", string? details = null)
    {
        Heading.Text = heading;
        Body.Text = body;
        Details.Text = details ?? "";
        Details.Visibility = details is null ? Visibility.Collapsed : Visibility.Visible;
        ActionButton.Content = action;
        ActionButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        ActionButton.IsEnabled = true;
        CloseButton.Content = close;
        CloseButton.IsEnabled = true;
        _next = next;
        ProgressArea.Visibility = Visibility.Hidden;
        Progress.IsIndeterminate = false;
    }

    private void ShowProgress(string activity, int? percent)
    {
        Activity.Text = activity;
        Percent.Text = percent is { } p ? $"{p}%" : "";
        Progress.IsIndeterminate = percent is null;
        Progress.Value = percent ?? 0;
        ProgressArea.Visibility = Visibility.Visible;
    }

    private async void OnAction(object sender, RoutedEventArgs e)
    {
        if (_next is { } step) await RunAsync(step);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private async Task RunAsync(Func<Task> step)
    {
        ActionButton.IsEnabled = false;
        try { await step(); }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_cts.IsCancellationRequested) return;
            ShowStep("That did not work", "Parachute could not be installed.", "Try again", CheckAsync, "Close",
                ex is SetupException ? ex.Message : ex.GetBaseException().Message);
        }
        finally { _installing = false; }
    }

    private async Task CheckAsync()
    {
        ShowStep("Parachute", "Proxmox Backup Client for Windows", null, null);
        ShowProgress("Looking up the latest version", null);
        _release = await Installer.FindLatestAsync(_cts.Token);
        var installed = await Task.Run(Installer.InstalledVersion);
        var latest = _release.Version;

        if (installed is not null && new Version(installed.Major, installed.Minor, installed.Build) >= latest)
        {
            ShowStep("Parachute is up to date", $"Version {installed.ToString(3)} is installed on this computer.", "Start Parachute", StartAsync, "Close");
        }
        else if (Installer.SignedInAsSomeoneElse(out string user))
        {
            ShowStep("Use your own account", $"You are signed in as {user}, but the Windows prompt was confirmed by {Environment.UserName}. " +
                $"Windows would install Parachute for {Environment.UserName} only.\n\n" +
                "Sign in to Windows with an administrator account and run Setup again.", null, null, "Close");
        }
        else if (installed is not null)
        {
            ShowStep($"Update Parachute to {latest}", $"Version {installed.ToString(3)} is installed now. Your servers, jobs and history are kept.\n\n" +
                "A backup that is running will be cancelled.", "Update", InstallAsync);
        }
        else
        {
            ShowStep($"Install Parachute {latest}", "Backs up this computer to a Proxmox Backup Server.\n\n" +
                "Setup downloads about 85 MB, installs the app and starts its backup service.", "Install", InstallAsync);
        }
    }

    private async Task InstallAsync()
    {
        ActionButton.IsEnabled = false;
        ShowProgress("Downloading", 0);
        int shown = 0;
        using var download = await Installer.DownloadAsync(_release!, p =>
        {
            if (Interlocked.Exchange(ref shown, p) == p) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_installing && !_cts.IsCancellationRequested) ShowProgress("Downloading", p);
            });
        }, _cts.Token);

        _installing = true;
        CloseButton.IsEnabled = false;   // Windows is changing the system now
        ShowProgress("Installing", null);
        await Task.Run(() => Installer.Install(download));
        ShowStep("Parachute is installed", "The backup service is running.\n\n" +
            "Start Parachute to add your backup server and create a backup job. Windows asks for permission when it starts.",
            "Start Parachute", StartAsync, "Close");
    }

    private async Task StartAsync()
    {
        await Task.Run(Installer.StartApp);
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_installing) e.Cancel = true;
        else _cts.Cancel();
        base.OnClosing(e);
    }

    // Colors of Windows 11 apps, in the mode the user chose for apps.

    private static bool UsesDarkMode() =>
#if DEBUG
        Environment.GetCommandLineArgs().Contains("--dark") ||
#endif
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    private void ApplyColors()
    {
        void Set(string name, string light, string dark)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_dark ? dark : light));
            brush.Freeze();
            Resources[name] = brush;
        }
        Set("Page", "#F3F3F3", "#202020");
        Set("Card", "#FFFFFF", "#2B2B2B");
        Set("Line", "#E0E0E0", "#3D3D3D");
        Set("Button", "#FBFBFB", "#373737");
        Set("Text", "#1B1B1B", "#FFFFFF");
        Set("TextSecondary", "#5C5C5C", "#C8C8C8");
        Set("Accent", "#0067C0", "#4CC2FF");
        Set("OnAccent", "#FFFFFF", "#000000");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int on = _dark ? 1 : 0;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20 /* dark title bar */, ref on, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
