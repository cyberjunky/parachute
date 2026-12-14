using System.Reflection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pbs.App.Helpers;
using Pbs.Core.Updates;

namespace Pbs.App.Services;

/// <summary>
/// Finds new releases (daily when switched on in Settings, or with the button there), starts Setup to install them,
/// and shows what changed the first time a new version opens. All members are used on the UI thread.
/// </summary>
public sealed class Updater
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);

    private readonly App _app;
    private readonly UpdateState _state = UpdateState.Load();
    private readonly DispatcherQueueTimer _timer;
    private bool _whatsNewDone;
    private bool _showing;

    public Updater(App app)
    {
        _app = app;
        _timer = app.Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMinutes(1);   // not while the app is still starting
        _timer.Tick += async (timer, _) =>
        {
            timer.Interval = TimeSpan.FromHours(1);   // also notices a day that passed in standby, and tries again when offline
            await CheckIfDueAsync();
        };
        _timer.Start();
    }

    /// <summary>The version of this app, in three parts as in the releases.</summary>
    public static Version Current { get; } = Version.Parse(
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+', '-')[0]);

    /// <summary>A check found another release, or the message about it was closed.</summary>
    public event EventHandler? Changed;

    public DateTime? LastCheck => _state.LastCheck;

    /// <summary>The newer release that the last check found, if any.</summary>
    public Version? Available => UpdateState.ToVersion(_state.Latest) is { } v && v > Current ? v : null;

    public bool ShowOnHome => Available is not null && _state.Dismissed != _state.Latest;

    public void Dismiss()
    {
        _state.Dismissed = _state.Latest;
        _state.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The daily check. Problems are not reported: the next hour tries again.</summary>
    public async Task CheckIfDueAsync()
    {
        if (!_app.Config.Settings.CheckForUpdates) return;
        if (LastCheck is { } last && DateTime.Now - last < CheckEvery && last <= DateTime.Now) return;
        try { await CheckAsync(); }
        catch (Exception) { return; }

        if (Available is not { } version || _state.Notified == _state.Latest) return;
        _state.Notified = _state.Latest;
        _state.Save();
        Notifications.Show($"Parachute {version} is available", "Open Parachute to see what is new and to update.");
    }

    private async Task<UpdateRelease> CheckAsync()
    {
        var release = await UpdateClient.FindLatestAsync();
        _state.Latest = release.Version.ToString();
        _state.LastCheck = DateTime.Now;
        _state.Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return release;
    }

    /// <summary>Checks now, shows the result and installs the update if the user wants it.</summary>
    public async Task CheckAndShowAsync()
    {
        if (_showing) return;
        _showing = true;
        try
        {
            UpdateRelease release;
            try { release = await CheckAsync(); }
            catch (Exception ex)
            {
                await Ui.MessageAsync("The latest version could not be looked up", $"Check the internet connection.\n\n{ex.GetBaseException().Message}");
                return;
            }
            if (release.Version <= Current)
            {
                await Ui.MessageAsync("Parachute is up to date", $"You have the latest version, {Current}.");
                return;
            }

            var changes = await UpdateClient.ChangesAsync(release, Current);
            var answer = await Ui.ShowDialogAsync(new ContentDialog
            {
                Title = $"Parachute {release.Version} is available",
                PrimaryButtonText = "Update",
                CloseButtonText = "Later",
                DefaultButton = ContentDialogButton.Primary,
                Content = changes.Count > 0 ? ReleaseNotes.Create(changes)
                    : new TextBlock { Text = $"This computer has version {Current}.", TextWrapping = TextWrapping.Wrap },
            });
            if (answer == ContentDialogResult.Primary) await StartSetupAsync(release);
        }
        finally { _showing = false; }
    }

    private async Task StartSetupAsync(UpdateRelease release)
    {
        // Without administrator rights the data folder cannot be written; Setup can still be downloaded by hand.
        if (!Elevation.IsElevated || release.SetupUrl is null)
        {
            Shell.Open(UpdateClient.ReleasePage);
            return;
        }
        _app.MainWindow?.ShowInfo(InfoBarSeverity.Informational, "", "Starting Setup. Windows asks for permission, then Setup installs the update.");
        try { Shell.StartDetached(await Task.Run(() => UpdateClient.DownloadSetupAsync(release))); }
        catch (Exception ex) { _app.MainWindow?.ShowError("The update could not be started", ex.GetBaseException().Message); }
    }

    /// <summary>The first time the window opens after an update: what changed since the version that ran before.</summary>
    public async Task ShowWhatsNewOnceAsync()
    {
        if (_whatsNewDone) return;
        _whatsNewDone = true;

        var before = UpdateState.ToVersion(_state.LastVersion);
        if (before == Current) return;
        _state.LastVersion = Current.ToString();
        if (!_state.Save()) return;   // it would show at every start

        var changes = Bundled();
        // No record: either a first install, or an update of a version that did not keep one. Then show this version only.
        if (before is not null) changes = Changelog.Between(changes, before, Current);
        else if (_app.Config.Servers.Count > 0) changes = changes.FindAll(e => e.Version == Current);
        else return;
        if (changes.Count > 0) await ShowNotesAsync($"Parachute was updated to {Current}", changes);
    }

    public Task ShowReleaseNotesAsync() => ShowNotesAsync("Release notes", Bundled());

    private static Task ShowNotesAsync(string title, List<ChangelogEntry> changes) =>
        Ui.ShowDialogAsync(new ContentDialog
        {
            Title = title, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close, Content = ReleaseNotes.Create(changes),
        });

    /// <summary>The changelog that comes with this version.</summary>
    private static List<ChangelogEntry> Bundled()
    {
        using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("CHANGELOG.md")!);
        return Changelog.Parse(reader.ReadToEnd());
    }
}
