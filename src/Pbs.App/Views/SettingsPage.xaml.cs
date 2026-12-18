using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pbs.App.Helpers;
using Pbs.App.Services;
using Pbs.Core.Config;
using Pbs.Core.Formats;

namespace Pbs.App.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loading;
    private bool _serviceBusy;

    public SettingsPage()
    {
        InitializeComponent();
        VersionText.Text = $"Version {Updater.Current} · .NET {Environment.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}";
        Loaded += (_, _) => App.Monitor.Changed += OnMonitorChanged;
        Unloaded += (_, _) => App.Monitor.Changed -= OnMonitorChanged;
    }

    private static App App => App.Current;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        App.ReloadConfig();
        _loading = true;
        var s = App.Config.Settings;
        CloseToTraySwitch.IsOn = s.CloseToNotificationArea;
        NotifyFailureSwitch.IsOn = s.NotifyOnFailure;
        NotifySuccessSwitch.IsOn = s.NotifyOnSuccess;
        ConcurrencyBox.Value = s.UploadConcurrency;
        UploadLimitBox.Value = s.UploadLimitMbps;
        LogDaysBox.Value = s.LogRetentionDays;
        DetailedLogsSwitch.IsOn = s.DetailedLogs;
        UpdatesSwitch.IsOn = s.CheckForUpdates;
        SignInSwitch.IsOn = SignInTask.IsEnabled();
        ShowEncryption();
        _loading = false;
        UpdateService();
        ShowLastCheck();
    }

    private void OnMonitorChanged(object? sender, EventArgs e) => UpdateService();

    private void UpdateService()
    {
        if (_serviceBusy) return;
        var state = App.Monitor.State;
        (ServiceGlyph.Glyph, ServiceGlyph.Foreground) = state switch
        {
            ServiceState.Running => ("", Ui.Res("SystemFillColorSuccessBrush")),
            ServiceState.NotInstalled => ("", Ui.Res("SystemFillColorCautionBrush")),
            _ => ("", Ui.Res("TextFillColorSecondaryBrush")),
        };
        ServiceTitle.Text = state switch
        {
            ServiceState.Running => "Backup service is running",
            ServiceState.Stopped => "Backup service is stopped",
            ServiceState.Starting => "Backup service is starting",
            ServiceState.Stopping => "Backup service is stopping",
            ServiceState.NotInstalled => "Backup service is not installed",
            _ => "Backup service state unknown",
        };
        ServiceText.Text = state == ServiceState.NotInstalled
            ? "Windows installs the service with the Parachute package, but only when an administrator installs the package. Install the package again as an administrator."
            : "Runs scheduled backups in the background, also when nobody is signed in. It starts with Windows.";
        StartStopButton.Visibility = state == ServiceState.NotInstalled ? Visibility.Collapsed : Visibility.Visible;
        StartStopButton.Content = state is ServiceState.Running or ServiceState.Starting ? "Stop" : "Start";
        bool elevated = Elevation.IsElevated;
        StartStopButton.IsEnabled = elevated && state is ServiceState.Running or ServiceState.Stopped;
    }

    private async Task ServiceActionAsync(string failureTitle, Func<Task<string?>> action)
    {
        _serviceBusy = true;
        ServiceBusy.IsActive = true;
        StartStopButton.IsEnabled = false;
        string? error;
        try { error = await action(); }
        catch (Exception ex) { error = ex.Message; }
        _serviceBusy = false;
        ServiceBusy.IsActive = false;
        await App.Monitor.PollAsync();
        UpdateService();
        if (error is not null) await Ui.MessageAsync(failureTitle, error);
    }

    private async void OnStartStop(object sender, RoutedEventArgs e)
    {
        bool running = App.Monitor.State is ServiceState.Running or ServiceState.Starting;
        if (running && App.Monitor.Status?.Active is { } run
            && !await Ui.ConfirmAsync("Stop the service?", $"“{run.JobName}” is being backed up and will be cancelled.", "Stop", destructive: true))
            return;
        await ServiceActionAsync(running ? "The service could not be stopped" : "The service could not be started", async () =>
        {
            if (running) await ServiceControl.StopAsync();
            else await ServiceControl.StartAsync();
            return null;
        });
    }

    private async void OnSignInToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool want = SignInSwitch.IsOn;
        var (ok, output) = await Task.Run(() => want ? SignInTask.Enable() : SignInTask.Disable());
        if (!ok)
        {
            _loading = true;
            SignInSwitch.IsOn = SignInTask.IsEnabled();
            _loading = false;
            await Ui.MessageAsync("The sign-in setting could not be changed", output);
        }
    }

    private void OnSettingChanged(object sender, RoutedEventArgs e) => _ = SaveAsync();

    private void OnNumberChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => _ = SaveAsync();

    private async Task SaveAsync()
    {
        if (_loading) return;
        var s = App.Config.Settings;
        s.CloseToNotificationArea = CloseToTraySwitch.IsOn;
        s.NotifyOnFailure = NotifyFailureSwitch.IsOn;
        s.NotifyOnSuccess = NotifySuccessSwitch.IsOn;
        s.DetailedLogs = DetailedLogsSwitch.IsOn;
        s.CheckForUpdates = UpdatesSwitch.IsOn;
        if (!double.IsNaN(ConcurrencyBox.Value)) s.UploadConcurrency = Math.Clamp((int)ConcurrencyBox.Value, 1, 32);
        s.UploadLimitMbps = double.IsNaN(UploadLimitBox.Value) ? 0 : Math.Clamp((int)UploadLimitBox.Value, 0, 100_000);
        if (!double.IsNaN(LogDaysBox.Value)) s.LogRetentionDays = Math.Clamp((int)LogDaysBox.Value, 7, 3650);
        try { await App.SaveConfigAsync(); }
        catch (Exception ex) { App.MainWindow!.ShowError("Settings could not be saved", ex.Message); }
    }

    // ---------------------------------------------------------------- encryption

    private List<string> _keys = [];   // fingerprints, in the order of KeyBox

    private void ShowEncryption()
    {
        bool loading = _loading;
        _loading = true;
        var s = App.Config.Settings;
        try { _keys = KeyStore.List(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _keys = []; }
        EncryptSwitch.IsOn = s.EncryptBackups;
        KeyBox.ItemsSource = _keys.Select(CryptKey.ShortFingerprint).ToList();
        KeyBox.SelectedIndex = s.EncryptionKey is { } used ? _keys.IndexOf(used) : -1;
        KeyBox.PlaceholderText = s.EncryptionKey is { } missing ? $"{CryptKey.ShortFingerprint(missing)} is not on this computer" : "Choose a key";
        KeyBox.Visibility = _keys.Count > 0 || s.EncryptionKey is not null ? Visibility.Visible : Visibility.Collapsed;
        ExportKeyButton.IsEnabled = KeyBox.SelectedIndex >= 0;
        DeleteKeyButton.IsEnabled = _keys.Count > 0;
        _loading = loading;
    }

    /// <summary>Runs a change of the encryption settings, saves it and shows the result; a failure changes nothing.</summary>
    private async Task ChangeEncryptionAsync(Func<AppSettings, Task> change)
    {
        var s = App.Config.Settings;
        var before = (s.EncryptBackups, s.EncryptionKey);
        try
        {
            await change(s);
            if (before != (s.EncryptBackups, s.EncryptionKey)) await App.SaveConfigAsync();
        }
        catch (Exception ex)
        {
            (s.EncryptBackups, s.EncryptionKey) = before;
            await Ui.MessageAsync("The encryption settings could not be changed", ex.Message);
        }
        ShowEncryption();
    }

    private async void OnEncryptToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = EncryptSwitch.IsOn;
        await ChangeEncryptionAsync(async s =>
        {
            if (on && (s.EncryptionKey is null || !_keys.Contains(s.EncryptionKey)))
                s.EncryptionKey = await EncryptionDialogs.FirstKeyAsync() ?? s.EncryptionKey;
            s.EncryptBackups = on && s.EncryptionKey is { } fp && KeyStore.Load(fp) is not null;
        });
    }

    private async void OnKeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || KeyBox.SelectedIndex < 0) return;
        string chosen = _keys[KeyBox.SelectedIndex];
        await ChangeEncryptionAsync(s => { s.EncryptionKey = chosen; return Task.CompletedTask; });
    }

    private async void OnCreateKey(object sender, RoutedEventArgs e) =>
        await ChangeEncryptionAsync(async s => s.EncryptionKey = await EncryptionDialogs.CreateAsync() ?? s.EncryptionKey);

    private async void OnImportKey(object sender, RoutedEventArgs e) =>
        await ChangeEncryptionAsync(async s =>
        {
            if (await EncryptionDialogs.ImportAsync() is not { } imported) return;
            // It may only be needed to restore older backups, so a key that is in use is not replaced.
            s.EncryptionKey ??= imported;
            App.MainWindow!.ShowInfo(InfoBarSeverity.Success, "", $"The key {CryptKey.ShortFingerprint(imported)} was imported. Backups made with it can now be restored.");
        });

    private async void OnExportKey(object sender, RoutedEventArgs e)
    {
        if (KeyBox.SelectedIndex < 0) return;
        string fingerprint = _keys[KeyBox.SelectedIndex];
        try { await EncryptionDialogs.ExportAsync(fingerprint); }
        catch (Exception ex) { await Ui.MessageAsync("The key file could not be saved", ex.Message); }
    }

    private async void OnDeleteKey(object sender, RoutedEventArgs e) =>
        await ChangeEncryptionAsync(async s =>
        {
            var deletable = _keys.Where(k => !(s.EncryptBackups && k == s.EncryptionKey)).ToList();
            if (deletable.Count == 0)
            {
                await Ui.MessageAsync("This key is in use", "New backups are encrypted with your only key. Turn encryption off or create another key first.");
                return;
            }
            if (await EncryptionDialogs.ChooseKeyToDeleteAsync(deletable) is not { } key) return;
            KeyStore.Delete(key, s);
            if (s.EncryptionKey == key) s.EncryptionKey = null;
            App.MainWindow!.ShowInfo(InfoBarSeverity.Success, "", $"The key {CryptKey.ShortFingerprint(key)} was deleted from this computer.");
        });

    private void ShowLastCheck() =>
        UpdatesText.Text = App.Updates.LastCheck is { } t ? $"Last checked: {Ui.When(t)}" : "";

    private async void OnUpdatesToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        await SaveAsync();
        await App.Updates.CheckIfDueAsync();
        ShowLastCheck();
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        UpdatesBusy.IsActive = true;
        try { await App.Updates.CheckAndShowAsync(); }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
            UpdatesBusy.IsActive = false;
            ShowLastCheck();
        }
    }

    private async void OnShowReleaseNotes(object sender, RoutedEventArgs e) => await App.Updates.ShowReleaseNotesAsync();

    private void OnShowLicense(object sender, RoutedEventArgs e) => Shell.Open(Path.Combine(AppContext.BaseDirectory, "LICENSE.txt"));
    private void OnDonatePayPal(object sender, RoutedEventArgs e) => Shell.Open("https://www.paypal.me/cyberjunkynl/");
    private void OnSponsorGitHub(object sender, RoutedEventArgs e) => Shell.Open("https://github.com/sponsors/cyberjunky");

    private void OnOpenLogsFolder(object sender, RoutedEventArgs e) => Shell.OpenLog(AppPaths.LogsDirectory);
}
