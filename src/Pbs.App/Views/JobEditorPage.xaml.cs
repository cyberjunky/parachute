using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Pbs.App.Helpers;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Protocol;

namespace Pbs.App.Views;

public sealed partial class JobEditorPage : Page
{
    private static readonly DayOfWeek[] WeekOrder =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    private readonly ObservableCollection<string> _sources = [];
    private readonly List<ToggleButton> _dayButtons = [];
    private readonly List<TimePicker> _timePickers = [];
    private JobConfig _job = new();
    private bool _isNew;
    private CancellationTokenSource? _loadCts;
    // The destination the job should point at. Kept apart from the combo boxes, which are refilled
    // whenever the server answers, so a saved choice is never lost while lists load or fail to load.
    private string _wantedStore = "";
    private string _wantedNamespace = "";   // "" is the root namespace
    private bool _fillingDestination;
    private const string RootNamespaceLabel = "(root)";

    public JobEditorPage()
    {
        InitializeComponent();
        SourcesList.ItemsSource = _sources;
        _sources.CollectionChanged += (_, _) => NoSources.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var day in WeekOrder)
        {
            var b = new ToggleButton { Content = day.ToString()[..3], Tag = day, MinWidth = 56 };
            _dayButtons.Add(b);
            DaysPanel.Children.Add(b);
        }
        BuildDriveMenu();
    }

    private static App App => App.Current;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        App.ReloadConfig();
        var existing = e.Parameter is Guid id ? App.Config.FindJob(id) : null;
        _isNew = existing is null;
        _job = existing?.Clone() ?? NewJob();
        Header.Text = _isNew ? "New backup job" : $"Edit “{_job.Name}”";
        Load(_job);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => _loadCts?.Cancel();

    private static JobConfig NewJob()
    {
        var job = new JobConfig
        {
            Name = "My files",
            ServerId = App.Config.Servers.FirstOrDefault()?.Id ?? Guid.Empty,
            Excludes = [.. ExcludeFilter.SuggestedPatterns],   // editable in the job
        };
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Directory.Exists(profile)) job.Sources.Add(profile);
        // A second job on the same machine gets its own group, so it does not share history with the first.
        if (App.Config.Jobs.Any(j => j.BackupId.Equals(job.BackupId, StringComparison.OrdinalIgnoreCase)))
            job.BackupId = $"{job.BackupId}-{App.Config.Jobs.Count + 1}";
        return job;
    }

    private void Load(JobConfig job)
    {
        NameBox.Text = job.Name;
        EnabledSwitch.IsOn = job.Enabled;

        ServerBox.ItemsSource = App.Config.Servers;
        _wantedStore = job.Datastore;
        _wantedNamespace = job.Namespace ?? "";
        FillDatastores([]);
        FillNamespaces([]);
        BackupIdBox.Text = job.BackupId;
        ServerBox.SelectedItem = App.Config.FindServer(job.ServerId) ?? App.Config.Servers.FirstOrDefault();

        _sources.Clear();
        foreach (var s in job.Sources) _sources.Add(s);
        NoSources.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        DefaultExcludesSwitch.IsOn = job.UseDefaultExcludes;
        ExcludesBox.Text = string.Join("\r", job.Excludes);
        VssSwitch.IsOn = job.UseVss;
        ReuseSwitch.IsOn = job.ReuseUnchangedFiles;
        VerifySwitch.IsOn = job.VerifyAfterBackup;

        var sch = job.Schedule;
        ScheduleKindBox.SelectedIndex = sch.Kind switch { ScheduleKind.Interval => 1, ScheduleKind.Manual => 2, _ => 0 };
        foreach (var b in _dayButtons) b.IsChecked = sch.Days.Contains((DayOfWeek)b.Tag);
        TimesPanel.Children.Clear();
        _timePickers.Clear();
        foreach (var t in sch.Times.Count > 0 ? sch.Times : [new TimeOnly(21, 0)]) AddTimeRow(t);
        IntervalBox.Value = Math.Max(1, sch.IntervalMinutes / 60.0);
        RunMissedBox.IsChecked = sch.RunMissed;
        UpdateScheduleVisibility();

        var r = job.Retention;
        RetentionSwitch.IsOn = r is { IsEmpty: false };
        SetKeep(KeepLast, r?.KeepLast ?? 7);
        SetKeep(KeepHourly, r is null ? null : r.KeepHourly);
        SetKeep(KeepDaily, r is null ? 14 : r.KeepDaily);
        SetKeep(KeepWeekly, r is null ? 8 : r.KeepWeekly);
        SetKeep(KeepMonthly, r is null ? 12 : r.KeepMonthly);
        SetKeep(KeepYearly, r is null ? null : r.KeepYearly);
        RetentionGrid.Visibility = RetentionSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetKeep(NumberBox box, int? value) => box.Value = value ?? double.NaN;
    private static int? GetKeep(NumberBox box) => double.IsNaN(box.Value) || box.Value <= 0 ? null : (int)box.Value;

    // ---------------------------------------------------------------- destination

    private async void OnServerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServerBox.SelectedItem is not ServerConfig server) return;
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = _loadCts.Token;
        DestinationError.IsOpen = false;

        string? secret = SecretStore.Load(server.Id);
        if (secret is null)
        {
            ShowDestinationError("No API token secret is stored for this server. Edit the server and enter the secret again.");
            return;
        }
        try
        {
            using var api = new PbsApiClient(server.ToEndpoint(secret, ""));
            var stores = await api.ListDatastoresAsync(ct);
            if (ct.IsCancellationRequested) return;
            var names = stores.Select(s => s.Store).ToList();
            if (_wantedStore.Length == 0 && names.Count > 0) _wantedStore = names[0];
            FillDatastores(names);
            if (names.Count == 0)
                ShowDestinationError($"The server accepted the API token {server.TokenId}, but the token cannot see any datastore. "
                    + "On the server, open Configuration → Access Control → Permissions and add the role DatastoreBackup (or DatastorePowerUser) "
                    + "on /datastore/<name> twice: once as a User Permission for the user and once as an API Token Permission for the token. "
                    + "A token with privilege separation only gets rights that both it and its user have.");
            else if (_wantedStore.Length > 0 && !names.Contains(_wantedStore))
                ShowDestinationError($"The datastore “{_wantedStore}” is not visible to this API token. Choose another datastore or check the token's permissions.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowDestinationError($"Could not load datastores: {ex.Message}"); }
    }

    private async void OnDatastoreChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingDestination || DatastoreBox.SelectedItem is not string store) return;
        if (store != _wantedStore)
        {
            _wantedStore = store;
            _wantedNamespace = "";   // namespaces belong to a datastore
        }
        if (ServerBox.SelectedItem is not ServerConfig server) return;
        string? secret = SecretStore.Load(server.Id);
        if (secret is null) return;
        var ct = _loadCts?.Token ?? default;
        try
        {
            using var api = new PbsApiClient(server.ToEndpoint(secret, store));
            var namespaces = await api.ListNamespacesAsync(store, ct);
            if (ct.IsCancellationRequested || store != _wantedStore) return;
            FillNamespaces([.. namespaces.Select(n => n.Ns).Where(n => n.Length > 0)]);
            await CheckGroupOwnerAsync();
        }
        catch (Exception) { FillNamespaces([]); }   // namespaces are optional; keep the saved one
    }

    private void OnNamespaceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingDestination || NamespaceBox.SelectedItem is not string ns) return;
        _wantedNamespace = ns == RootNamespaceLabel ? "" : ns;
        _ = CheckGroupOwnerAsync();
    }

    private void OnBackupIdLostFocus(object sender, RoutedEventArgs e) => _ = CheckGroupOwnerAsync();

    /// <summary>
    /// Warns when host/&lt;group&gt; already exists and belongs to another user or token: the server
    /// would refuse every backup ("backup owner check failed").
    /// </summary>
    private async Task CheckGroupOwnerAsync()
    {
        OwnerWarning.IsOpen = false;
        string group = BackupIdBox.Text.Trim();
        if (ServerBox.SelectedItem is not ServerConfig server || _wantedStore.Length == 0 || group.Length == 0) return;
        string? secret = SecretStore.Load(server.Id);
        if (secret is null) return;
        try
        {
            using var api = new PbsApiClient(server.ToEndpoint(secret, _wantedStore));
            var groups = await api.ListGroupsAsync(_wantedStore, _wantedNamespace.Length == 0 ? null : _wantedNamespace, _loadCts?.Token ?? default);
            var match = groups.FirstOrDefault(g => g.BackupType == BackupType.Host && g.BackupId == group);
            if (match?.Owner is { } owner && !owner.Equals(server.TokenId, StringComparison.Ordinal)
                && BackupIdBox.Text.Trim() == group)
            {
                OwnerWarning.Message = PbsApiClient.OwnerMismatchMessage(server.TokenId, owner);
                OwnerWarning.IsOpen = true;
            }
        }
        catch (Exception) { /* informational only; the backup reports real errors */ }
    }

    /// <summary>Shows the server's datastores plus the job's own, and selects the job's.</summary>
    private void FillDatastores(List<string> names)
    {
        if (_wantedStore.Length > 0 && !names.Contains(_wantedStore)) names.Insert(0, _wantedStore);
        _fillingDestination = true;
        try
        {
            DatastoreBox.ItemsSource = names;
            DatastoreBox.SelectedItem = _wantedStore.Length > 0 ? _wantedStore : null;
            DatastoreBox.PlaceholderText = names.Count == 0 ? "No datastore available" : "Choose a datastore";
        }
        finally { _fillingDestination = false; }
        // Selecting while filling does not count as a change, so load the namespaces here.
        if (DatastoreBox.SelectedItem is not null) OnDatastoreChanged(DatastoreBox, null!);
    }

    private void FillNamespaces(List<string> names)
    {
        names.Sort(StringComparer.OrdinalIgnoreCase);
        names.Insert(0, RootNamespaceLabel);
        if (_wantedNamespace.Length > 0 && !names.Contains(_wantedNamespace)) names.Add(_wantedNamespace);
        _fillingDestination = true;
        try
        {
            NamespaceBox.ItemsSource = names;
            NamespaceBox.SelectedItem = _wantedNamespace.Length > 0 ? _wantedNamespace : RootNamespaceLabel;
        }
        finally { _fillingDestination = false; }
    }

    private void ShowDestinationError(string message)
    {
        DestinationError.Message = message;
        DestinationError.IsOpen = true;
    }

    // ---------------------------------------------------------------- sources

    private async void OnAddFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(App.MainWindow!.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                CommitButtonText = "Back up this folder",
            };
            var result = await picker.PickSingleFolderAsync();
            if (result?.Path is { Length: > 0 } path) AddSource(path);
        }
        catch (Exception ex) { await Ui.MessageAsync("Folder picker failed", ex.Message); }
    }

    private void BuildDriveMenu()
    {
        DriveMenu.Items.Clear();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
            string label = string.IsNullOrEmpty(drive.VolumeLabel) ? "Local Disk" : drive.VolumeLabel;
            var item = new MenuFlyoutItem
            {
                Text = $"{label} ({drive.Name.TrimEnd('\\')})  ·  {Core.Logging.Format.Bytes(drive.TotalSize - drive.TotalFreeSpace)} used",
                Tag = drive.RootDirectory.FullName,
            };
            item.Click += (s, _) => AddSource((string)((MenuFlyoutItem)s).Tag);
            DriveMenu.Items.Add(item);
        }
        if (DriveMenu.Items.Count == 0) DriveMenu.Items.Add(new MenuFlyoutItem { Text = "No local drives found", IsEnabled = false });
    }

    /// <summary>
    /// Adds the personal folders (Documents, Desktop, Pictures, Music, Videos, Downloads) of every
    /// user profile: their files without the rest of the profile (AppData, caches, settings).
    /// </summary>
    private void OnAddUserFolders(object sender, RoutedEventArgs e)
    {
        string usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? @"C:\Users";
        string[] names = ["Documents", "Desktop", "Pictures", "Music", "Videos", "Downloads"];
        var candidates = new List<string>();

        // The signed-in user's folders may have been moved (for example into OneDrive): use their real location.
        candidates.AddRange(new[]
        {
            Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
        }.Select(f => Environment.GetFolderPath(f)));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        try
        {
            foreach (var profile in Directory.EnumerateDirectories(usersRoot))
            {
                string n = Path.GetFileName(profile);
                if (n is "Public" or "Default" or "Default User" or "All Users") continue;
                candidates.AddRange(names.Select(name => Path.Combine(profile, name)));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }

        var added = new List<string>();
        var coveredBy = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates.Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(path)) continue;
            if (CoveringSource(path) is { } cover) coveredBy.Add(cover);
            else if (AddSource(path)) added.Add(path);
        }

        string covered = string.Join(", ", coveredBy);
        SourcesInfo.Message = added.Count switch
        {
            0 when coveredBy.Count > 0 =>
                $"Nothing to add: the personal folders are already included through {covered}. " +
                "To back up only the personal folders, remove that entry and click Add user folders again.",
            0 => "No personal folders were found in the user profiles on this PC.",
            _ => $"Added {added.Count} personal folder{(added.Count == 1 ? "" : "s")}."
                 + (coveredBy.Count > 0 ? $" Others are already included through {covered}." : ""),
        };
        SourcesInfo.Severity = added.Count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational;
        SourcesInfo.IsOpen = true;
    }

    /// <summary>The selected source that already contains <paramref name="path"/>, if any.</summary>
    private string? CoveringSource(string path)
    {
        string norm = Path.GetFullPath(path).TrimEnd('\\') + "\\";
        return _sources.FirstOrDefault(s => norm.StartsWith(s.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private bool AddSource(string path)
    {
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            _ = Ui.MessageAsync("Network folders are not supported", "Choose a folder on a local drive. Network shares should be backed up on the computer that hosts them.");
            return false;
        }
        string norm = path.TrimEnd('\\') + "\\";
        foreach (var existing in _sources)
        {
            string ex = existing.TrimEnd('\\') + "\\";
            if (norm.StartsWith(ex, StringComparison.OrdinalIgnoreCase)) return false;   // already covered
        }
        // A new parent replaces children it contains.
        foreach (var child in _sources.Where(s => (s.TrimEnd('\\') + "\\").StartsWith(norm, StringComparison.OrdinalIgnoreCase)).ToList())
            _sources.Remove(child);
        _sources.Add(path);
        return true;
    }

    private void OnRemoveSource(object sender, RoutedEventArgs e) => _sources.Remove((string)((FrameworkElement)sender).Tag);

    // ---------------------------------------------------------------- schedule

    private void OnScheduleKindChanged(object sender, SelectionChangedEventArgs e) => UpdateScheduleVisibility();

    private void UpdateScheduleVisibility()
    {
        if (DailyPanel is null) return;
        int i = ScheduleKindBox.SelectedIndex;
        DailyPanel.Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed;
        IntervalPanel.Visibility = i == 1 ? Visibility.Visible : Visibility.Collapsed;
        RunMissedBox.Visibility = i == 2 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnAddTime(object sender, RoutedEventArgs e) =>
        AddTimeRow(_timePickers.Count > 0 ? TimeOnly.FromTimeSpan(_timePickers[^1].Time).AddHours(6) : new TimeOnly(12, 0));

    private void AddTimeRow(TimeOnly time)
    {
        var picker = new TimePicker { Time = time.ToTimeSpan(), ClockIdentifier = "24HourClock", MinuteIncrement = 5 };
        var remove = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 12 }, Padding = new Thickness(8) };
        ToolTipService.SetToolTip(remove, "Remove this time");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { picker, remove } };
        remove.Click += (_, _) =>
        {
            if (_timePickers.Count <= 1) return;
            _timePickers.Remove(picker);
            TimesPanel.Children.Remove(row);
        };
        _timePickers.Add(picker);
        TimesPanel.Children.Add(row);
    }

    private void OnAddSuggestedExcludes(object sender, RoutedEventArgs e)
    {
        var current = ExcludesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var merged = ExcludeFilter.MergeSuggested(current, out int added);
        ExcludesBox.Text = string.Join("\r", merged);
        SuggestedResult.Text = added == 0 ? "All suggested exclusions are already in the list." : $"Added {added} pattern{(added == 1 ? "" : "s")}. Save the job to apply.";
    }

    private void OnRetentionToggled(object sender, RoutedEventArgs e) =>
        RetentionGrid.Visibility = RetentionSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;

    // ---------------------------------------------------------------- save

    private string? Validate(JobConfig job)
    {
        if (string.IsNullOrWhiteSpace(job.Name)) return "Enter a name for the job.";
        if (App.Config.FindServer(job.ServerId) is null) return "Choose a server.";
        if (string.IsNullOrWhiteSpace(job.Datastore)) return "Choose a datastore.";
        if (!System.Text.RegularExpressions.Regex.IsMatch(job.BackupId, "^[A-Za-z0-9_][A-Za-z0-9._-]*$"))
            return "The backup group name may contain only letters, digits, '.', '_' and '-'.";
        if (job.Sources.Count == 0) return "Add at least one folder or drive to back up.";
        if (job.Schedule.Kind == ScheduleKind.Daily && job.Schedule.Days.Count == 0) return "Choose at least one day.";
        if (job.Retention is { IsEmpty: true }) return "Enter how many snapshots to keep, or turn off removing old snapshots.";
        // Jobs may share a backup group only when they back up the same data: otherwise each run compares
        // against the other job's snapshot (and reads everything again), and retention removes the other's snapshots.
        var clash = App.Config.Jobs.FirstOrDefault(j => j.Id != job.Id && j.ServerId == job.ServerId
            && j.Datastore == job.Datastore && (j.Namespace ?? "") == (job.Namespace ?? "")
            && j.BackupId.Equals(job.BackupId, StringComparison.OrdinalIgnoreCase)
            && !JobGroups.SameData(j, job));
        if (clash is not null)
            return $"The job “{clash.Name}” already uses this backup group for other folders or settings. Jobs in one group "
                + "should back up the same data; give this job its own group name.";
        return null;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var job = _job.Clone();
        job.Name = NameBox.Text.Trim();
        job.Enabled = EnabledSwitch.IsOn;
        job.ServerId = (ServerBox.SelectedItem as ServerConfig)?.Id ?? Guid.Empty;
        job.Datastore = _wantedStore;
        job.Namespace = _wantedNamespace.Length == 0 ? null : _wantedNamespace;
        job.BackupId = BackupIdBox.Text.Trim();
        job.Sources = [.. _sources];
        job.UseDefaultExcludes = DefaultExcludesSwitch.IsOn;
        job.Excludes = [.. ExcludesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ExcludeFilter.ExpandVariables)];
        job.UseVss = VssSwitch.IsOn;
        job.ReuseUnchangedFiles = ReuseSwitch.IsOn;
        job.VerifyAfterBackup = VerifySwitch.IsOn;
        job.Schedule = new ScheduleConfig
        {
            Kind = ScheduleKindBox.SelectedIndex switch { 1 => ScheduleKind.Interval, 2 => ScheduleKind.Manual, _ => ScheduleKind.Daily },
            Days = [.. _dayButtons.Where(b => b.IsChecked == true).Select(b => (DayOfWeek)b.Tag)],
            Times = [.. _timePickers.Select(p => TimeOnly.FromTimeSpan(p.Time)).Distinct().Order()],
            IntervalMinutes = (int)Math.Round((double.IsNaN(IntervalBox.Value) ? 4 : IntervalBox.Value) * 60),
            RunMissed = RunMissedBox.IsChecked == true,
        };
        job.Retention = RetentionSwitch.IsOn
            ? new RetentionPolicy(GetKeep(KeepLast), GetKeep(KeepHourly), GetKeep(KeepDaily), GetKeep(KeepWeekly), GetKeep(KeepMonthly), GetKeep(KeepYearly))
            : null;

        if (Validate(job) is { } error)
        {
            SaveError.Message = error;
            SaveError.IsOpen = true;
            return;
        }
        SaveError.IsOpen = false;

        int index = App.Config.Jobs.FindIndex(j => j.Id == job.Id);
        if (index >= 0) App.Config.Jobs[index] = job;
        else App.Config.Jobs.Add(job);
        try
        {
            await App.SaveConfigAsync();
        }
        catch (Exception ex)
        {
            SaveError.Message = $"Settings could not be saved: {ex.Message}";
            SaveError.IsOpen = true;
            App.ReloadConfig();
            return;
        }
        App.MainWindow!.ShowInfo(_isNew ? $"“{job.Name}” was created. {job.Schedule.Describe()}." : $"“{job.Name}” was saved.");
        App.MainWindow!.Navigate("jobs");
    }

    private void OnCancel(object sender, RoutedEventArgs e) => App.MainWindow!.Navigate("jobs");
}
