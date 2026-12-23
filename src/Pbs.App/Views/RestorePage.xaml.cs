using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Pbs.App.Helpers;
using Pbs.App.Services;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Logging;
using Pbs.Core.Protocol;
using Pbs.Core.Pxar;
using Pbs.Core.Restore;

namespace Pbs.App.Views;

public sealed record GroupItem(BackupGroupInfo Group)
{
    public string Label => $"{Group.BackupType}/{Group.BackupId}  ({Group.BackupCount})";
}

public sealed record SnapshotItem(SnapshotInfo Snapshot)
{
    public string Label => Snapshot.Time.LocalDateTime.ToString("g")
        + (Snapshot.Size is { } s ? $"  ·  {Format.Bytes(s)}" : "")
        + (Snapshot.Files?.Any(f => f.CryptMode == CryptModes.Encrypt) == true ? "  ·  encrypted" : "")
        + (Snapshot.Verification?.State is "failed" ? "  ·  verify failed" : "");
}

public sealed class EntryItem(PxarEntry entry)
{
    public PxarEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string Glyph => Entry.Kind switch
    {
        PxarKind.Directory => "",   // Folder
        PxarKind.Symlink or PxarKind.Hardlink => "",   // Link
        _ => "",                    // Document
    };
    public Brush GlyphBrush => Entry.IsDirectory ? Ui.Res("SystemFillColorCautionBrush") : Ui.Res("TextFillColorSecondaryBrush");
    public string Modified => Entry.Stat.MTime.LocalDateTime.ToString("g");
    public string SizeText => Entry.Kind == PxarKind.File ? Format.Bytes(Entry.Size) : "";
}

public sealed partial class RestorePage : Page
{
    private readonly ObservableCollection<EntryItem> _entries = [];
    private readonly ObservableCollection<string> _crumbs = [];
    private readonly List<PxarEntry> _stack = [];   // root … current folder
    private SnapshotBrowser? _browser;
    private PxarReader? _reader;
    private SnapshotRef? _snapshot;                // the snapshot being shown, also while its connection is closed
    private PbsEndpoint? _snapshotEndpoint;
    private readonly DispatcherTimer _idle = new() { Interval = IdleLimit };
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(1);
    private string? _archive;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _restoreCts;
    private Guid? _preferredJob;
    private bool _suppress;
    private DateTime _listedAt = DateTime.MinValue;   // when the groups and snapshots were last fetched

    public RestorePage()
    {
        InitializeComponent();
        Entries.ItemsSource = _entries;
        Crumbs.ItemsSource = _crumbs;
        NavigationCacheMode = NavigationCacheMode.Required;   // keep the open snapshot while switching pages
        _idle.Tick += async (_, _) => await ReleaseSnapshotAsync();
        App.Monitor.RunFinished += async (_, _) =>
        {
            // A new snapshot: show it right away, unless the user is browsing inside a snapshot.
            if (IsLoaded && _stack.Count <= 1) await LoadGroupsAsync();
        };
    }

    /// <summary>A backup finished after the lists were fetched, so they miss its snapshot.</summary>
    private bool ListsAreStale =>
        App.Monitor.Status?.Jobs.Max(j => j.State.LastFinished) is { } last && last > _listedAt;

    private static App App => App.Current;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _preferredJob = e.Parameter as Guid?;
        if (ServerBox.ItemsSource is null || _preferredJob is not null)
        {
            App.ReloadConfig();
            ServerBox.ItemsSource = App.Config.Servers;
            var job = _preferredJob is { } id ? App.Config.FindJob(id) : App.Config.Jobs.FirstOrDefault();
            ServerBox.SelectedItem = (job is null ? null : App.Config.FindServer(job.ServerId)) ?? App.Config.Servers.FirstOrDefault();
            if (App.Config.Servers.Count == 0) SetPlaceholder("Add a server first (Servers page).");
        }
        else if (ListsAreStale && DatastoreBox.SelectedItem is not null)
            _ = LoadGroupsAsync();
    }

    protected override async void OnNavigatedFrom(NavigationEventArgs e) => await ReleaseSnapshotAsync();

    /// <summary>
    /// Closes the connection to the shown snapshot but keeps the page as it is. While it is open the server
    /// locks the snapshot and cannot prune it, so it must not stay open behind another page or in the tray.
    /// </summary>
    private async Task ReleaseSnapshotAsync()
    {
        if (_restoreCts is not null || Busy.IsActive) return;   // in use; the timer tries again
        _idle.Stop();
        if (_browser is not { } b) return;
        _browser = null;
        _reader = null;
        try { await b.DisposeAsync(); } catch (Exception) { }
    }

    /// <summary>Opens the shown snapshot again after <see cref="ReleaseSnapshotAsync"/>. The caller has set Busy.</summary>
    private async Task<PxarReader?> ReaderAsync(CancellationToken ct)
    {
        _idle.Stop();
        _idle.Start();
        if (_reader is not null || _snapshot is not { } snapshot || _snapshotEndpoint is not { } ep || _archive is not { } archive) return _reader;
        if (_browser is null)
        {
            var opened = await SnapshotBrowser.OpenAsync(ep, snapshot, KeyStore.Load, ct);
            if (_snapshot != snapshot || _browser is not null)
            {
                await opened.DisposeAsync();   // another snapshot was chosen meanwhile
                return null;
            }
            _browser = opened;
        }
        var reader = await _browser.GetReaderAsync(archive, ct);
        return _snapshot == snapshot && _archive == archive ? _reader = reader : null;
    }

    private JobConfig? PreferredJob =>
        _preferredJob is { } id ? App.Config.FindJob(id)
        : App.Config.Jobs.FirstOrDefault(j => j.ServerId == (ServerBox.SelectedItem as ServerConfig)?.Id);

    private PbsEndpoint? Endpoint()
    {
        if (ServerBox.SelectedItem is not ServerConfig server) return null;
        string? secret = SecretStore.Load(server.Id);
        if (secret is null)
        {
            ShowError("No API token secret is stored for this server. Edit the server and enter the secret again.");
            return null;
        }
        return server.ToEndpoint(secret, DatastoreBox.SelectedItem as string ?? "", Namespace);
    }

    private string? Namespace => NamespaceBox.SelectedItem is string ns && ns.Length > 0 && ns != RootNs ? ns : null;
    private const string RootNs = "(root)";

    private CancellationToken NewLoad()
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        ErrorBar.IsOpen = false;
        return _loadCts.Token;
    }

    private async Task LoadAsync(Func<PbsApiClient, CancellationToken, Task> action)
    {
        var ep = Endpoint();
        if (ep is null) return;
        var ct = NewLoad();
        Busy.IsActive = true;
        try
        {
            using var api = new PbsApiClient(ep);
            await action(api, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy.IsActive = false; }
    }

    // ---------------------------------------------------------------- cascading selectors

    private async void OnServerChanged(object sender, SelectionChangedEventArgs e)
    {
        await CloseSnapshotAsync();
        DatastoreBox.ItemsSource = null;
        await LoadAsync(async (api, ct) =>
        {
            var stores = (await api.ListDatastoresAsync(ct)).Select(s => s.Store).ToList();
            DatastoreBox.ItemsSource = stores;
            DatastoreBox.SelectedItem = stores.FirstOrDefault(s => s == PreferredJob?.Datastore) ?? stores.FirstOrDefault();
            if (stores.Count == 0) SetPlaceholder("The API token cannot see any datastores (check user and token permissions).");
        });
    }

    private async void OnDatastoreChanged(object sender, SelectionChangedEventArgs e)
    {
        await CloseSnapshotAsync();
        NamespaceBox.ItemsSource = null;
        if (DatastoreBox.SelectedItem is not string store) return;
        List<string> list = [RootNs];
        await LoadAsync(async (api, ct) =>
        {
            try { list.AddRange((await api.ListNamespacesAsync(store, ct)).Select(n => n.Ns).Where(n => n.Length > 0)); }
            catch (PbsException) { }   // listing namespaces needs extra rights; the root is always there
        });
        NamespaceBox.ItemsSource = list;
        NamespaceBox.SelectedItem = list.FirstOrDefault(n => n == PreferredJob?.Namespace) ?? RootNs;
    }

    private async void OnNamespaceChanged(object sender, SelectionChangedEventArgs e) => await LoadGroupsAsync();

    private async Task LoadGroupsAsync()
    {
        string? current = (GroupBox.SelectedItem as GroupItem)?.Group.BackupId;   // keep the user's choice
        await CloseSnapshotAsync();
        GroupBox.ItemsSource = null;
        if (DatastoreBox.SelectedItem is not string store || NamespaceBox.SelectedItem is null) return;
        _listedAt = DateTime.Now;
        await LoadAsync(async (api, ct) =>
        {
            var groups = (await api.ListGroupsAsync(store, Namespace, ct))
                .Where(g => g.BackupType == "host")
                .OrderByDescending(g => g.LastBackup)
                .Select(g => new GroupItem(g)).ToList();
            GroupBox.ItemsSource = groups;
            GroupBox.SelectedItem = groups.FirstOrDefault(g => g.Group.BackupId.Equals(current, StringComparison.OrdinalIgnoreCase))
                                    ?? groups.FirstOrDefault(g => g.Group.BackupId.Equals(PreferredJob?.BackupId, StringComparison.OrdinalIgnoreCase))
                                    ?? groups.FirstOrDefault();
            if (groups.Count == 0) SetPlaceholder("There are no file backups in this datastore yet.");
        });
    }

    private async void OnGroupChanged(object sender, SelectionChangedEventArgs e)
    {
        await CloseSnapshotAsync();
        SnapshotBox.ItemsSource = null;
        if (DatastoreBox.SelectedItem is not string store || GroupBox.SelectedItem is not GroupItem g) return;
        await LoadAsync(async (api, ct) =>
        {
            var snaps = (await api.ListSnapshotsAsync(store, Namespace, g.Group.BackupType, g.Group.BackupId, ct))
                .Select(s => new SnapshotItem(s)).ToList();
            SnapshotBox.ItemsSource = snaps;
            SnapshotBox.SelectedItem = snaps.FirstOrDefault();
        });
    }

    private async void OnSnapshotChanged(object sender, SelectionChangedEventArgs e)
    {
        await CloseSnapshotAsync();
        if (SnapshotBox.SelectedItem is not SnapshotItem s) return;
        var ep = Endpoint();
        if (ep is null) return;
        var ct = NewLoad();
        Busy.IsActive = true;
        SetPlaceholder("Opening snapshot…");
        try
        {
            var snapshot = new SnapshotRef(s.Snapshot.BackupType, s.Snapshot.BackupId, s.Snapshot.BackupTime);
            var browser = await SnapshotBrowser.OpenAsync(ep, snapshot, KeyStore.Load, ct);
            if (ct.IsCancellationRequested) { await browser.DisposeAsync(); return; }
            _browser = browser;
            _snapshot = snapshot;
            _snapshotEndpoint = ep;
            _idle.Start();
            _suppress = true;
            ArchiveBox.ItemsSource = browser.Archives.ToList();
            ArchiveBox.SelectedIndex = 0;
            ArchiveBox.Visibility = browser.Archives.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            _suppress = false;
            await OpenArchiveAsync(browser.Archives[0]);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetPlaceholder("This snapshot could not be opened.");
            ShowError(ex.Message);
        }
        finally { Busy.IsActive = false; }
    }

    private async void OnArchiveChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppress && ArchiveBox.SelectedItem is string archive) await OpenArchiveAsync(archive);
    }

    private async Task OpenArchiveAsync(string archive)
    {
        if (_snapshot is null) return;
        Busy.IsActive = true;
        try
        {
            _archive = archive;
            _reader = null;
            if (_browser is { } open) _reader = await open.GetReaderAsync(archive, _loadCts?.Token ?? default);
            else await ReaderAsync(default);
            if (_reader is null) return;
            _stack.Clear();
            _stack.Add(await _reader.GetRootAsync());
            await ShowFolderAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy.IsActive = false; }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await LoadGroupsAsync();

    private async Task CloseSnapshotAsync()
    {
        _entries.Clear();
        _crumbs.Clear();
        _stack.Clear();
        _reader = null;
        _archive = null;
        _snapshot = null;
        _snapshotEndpoint = null;
        _idle.Stop();
        UpButton.IsEnabled = false;
        RestoreButton.IsEnabled = false;
        ArchiveBox.Visibility = Visibility.Collapsed;
        SetPlaceholder("Choose a snapshot to see its files.");
        if (_browser is { } b)
        {
            _browser = null;
            try { await b.DisposeAsync(); } catch (Exception) { }
        }
    }

    // ---------------------------------------------------------------- browsing

    private async Task ShowFolderAsync()
    {
        if (_snapshot is null || _stack.Count == 0) return;
        Busy.IsActive = true;
        try
        {
            if (await ReaderAsync(default) is not { } reader || _stack.Count == 0) return;
            var list = await reader.ListAsync(_stack[^1]);
            _entries.Clear();
            foreach (var entry in list.OrderBy(x => x.IsDirectory ? 0 : 1).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
                _entries.Add(new EntryItem(entry));

            _crumbs.Clear();
            _crumbs.Add(SnapshotBox.SelectedItem is SnapshotItem s ? s.Snapshot.Time.LocalDateTime.ToString("g") : "Snapshot");
            // The root of files.pxar holds drive letters: show "C:" rather than "C".
            for (int i = 1; i < _stack.Count; i++)
                _crumbs.Add(i == 1 && _stack[i].Name.Length == 1 ? _stack[i].Name + ":" : _stack[i].Name);

            UpButton.IsEnabled = _stack.Count > 1;
            Placeholder.Visibility = _entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PlaceholderText.Text = "This folder is empty.";
            UpdateSelection();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy.IsActive = false; }
    }

    private async void OnEntryDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is EntryItem { Entry.IsDirectory: true } item)
        {
            _stack.Add(item.Entry);
            await ShowFolderAsync();
        }
    }

    private async void OnEntriesKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && Entries.SelectedItems.Count == 1 && Entries.SelectedItem is EntryItem { Entry.IsDirectory: true } item)
        {
            e.Handled = true;
            _stack.Add(item.Entry);
            await ShowFolderAsync();
        }
        else if (e.Key == Windows.System.VirtualKey.Back && _stack.Count > 1)
        {
            e.Handled = true;
            _stack.RemoveAt(_stack.Count - 1);
            await ShowFolderAsync();
        }
    }

    private async void OnUp(object sender, RoutedEventArgs e)
    {
        if (_stack.Count <= 1) return;
        _stack.RemoveAt(_stack.Count - 1);
        await ShowFolderAsync();
    }

    private async void OnCrumbClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        int keep = args.Index + 1;
        if (keep >= _stack.Count) return;
        _stack.RemoveRange(keep, _stack.Count - keep);
        await ShowFolderAsync();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();

    private void UpdateSelection()
    {
        var selected = Entries.SelectedItems.Cast<EntryItem>().ToList();
        bool busy = _restoreCts is not null;
        if (selected.Count == 0)
        {
            bool atRoot = _stack.Count <= 1;
            RestoreButtonText.Text = atRoot ? "Restore everything…" : $"Restore “{_crumbs.LastOrDefault()}”…";
            SelectionText.Text = _snapshot is null ? "" : "Select files and folders, or restore the whole folder you are in.";
            RestoreButton.IsEnabled = !busy && _snapshot is not null && _stack.Count > 0;
        }
        else
        {
            long bytes = selected.Where(s => s.Entry.Kind == PxarKind.File).Sum(s => s.Entry.Size);
            int folders = selected.Count(s => s.Entry.IsDirectory);
            RestoreButtonText.Text = $"Restore {selected.Count} item{(selected.Count == 1 ? "" : "s")}…";
            SelectionText.Text = folders > 0
                ? $"{selected.Count} selected ({folders} folder{(folders == 1 ? "" : "s")}; files total {Format.Bytes(bytes)})"
                : $"{selected.Count} selected ({Format.Bytes(bytes)})";
            RestoreButton.IsEnabled = !busy;
        }
    }

    // ---------------------------------------------------------------- restore

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null || _archive is not { } archive || _stack.Count == 0) return;
        var selected = Entries.SelectedItems.Cast<EntryItem>().Select(i => i.Entry).ToList();
        if (selected.Count == 0)
        {
            // Nothing selected: the folder being shown (the root restores each drive folder it contains).
            selected = _stack.Count == 1 ? [.. _entries.Select(i => i.Entry)] : [_stack[^1]];
        }
        if (selected.Count == 0) return;

        var options = await RestoreDialog.ShowAsync(selected);
        if (options is null) return;

        _restoreCts = new CancellationTokenSource();
        var ct = _restoreCts.Token;
        RestoreButton.IsEnabled = false;
        CancelButton.IsEnabled = true;   // the previous restore may have been cancelled
        CancelButton.Visibility = Visibility.Visible;
        RestoreProgress.Visibility = Visibility.Visible;
        RestoreProgress.IsIndeterminate = true;
        SelectionText.Text = "Preparing restore…";

        var warnings = new List<string>();
        void Collect(LogLevel level, string message)
        {
            if (level >= LogLevel.Warning) lock (warnings) if (warnings.Count < 200) warnings.Add(message);
        }

        // Like a backup, a restore keeps a log in the logs folder and a line in Activity.
        var started = DateTime.Now;
        string where = options.Value.Target ?? "the original location";
        var snapshot = (SnapshotBox.SelectedItem as SnapshotItem)?.Snapshot;
        string logFile = Path.Combine(AppPaths.LogsDirectory, started.ToString("yyyy-MM"), $"Restore_{started:yyyyMMdd-HHmmss}.log");
        FileJobLog? fileLog = null;
        try { fileLog = new FileJobLog(logFile, Collect) { Detailed = App.Config.Settings.DetailedLogs }; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        IJobLog log = fileLog ?? (IJobLog)new DelegateJobLog(Collect);
        log.Info($"Restore from {(ServerBox.SelectedItem as ServerConfig)?.DisplayName} › {DatastoreBox.SelectedItem}"
            + (Namespace is { } ns ? $" › {ns}" : "")
            + (snapshot is null ? "" : $", snapshot {snapshot.BackupType}/{snapshot.BackupId} of {DateTimeOffset.FromUnixTimeSeconds(snapshot.BackupTime).LocalDateTime:g}"));
        log.Info($"Restoring to {where}, existing files: {options.Value.Mode}");
        foreach (var entry in selected) log.Info($"  {entry.Path}");
        var dispatcher = App.Dispatcher;
        RestoreResult result;
        try
        {
            var items = selected.Select(entry => new RestoreItem(archive, entry)).ToList();
            await ReaderAsync(ct);   // the connection may have been closed while the page was idle
            var browser = _browser ?? throw new IOException("The snapshot could not be opened.");
            result = await Task.Run(() => RestoreEngine.RunAsync(browser, items, options.Value.Target, options.Value.Mode, log,
                p => dispatcher.TryEnqueue(() => ShowProgress(p)), ct), ct);
        }
        catch (OperationCanceledException) { result = new RestoreResult(RunOutcome.Cancelled, 0, 0, 0, null); }
        catch (Exception ex) { result = new RestoreResult(RunOutcome.Failed, 0, 0, 0, ex.Message); }
        finally
        {
            _restoreCts.Dispose();
            _restoreCts = null;
            CancelButton.Visibility = Visibility.Collapsed;
            RestoreProgress.Visibility = Visibility.Collapsed;
            UpdateSelection();
        }
        if (result.Outcome == RunOutcome.Failed && result.Error is { } failure) log.Error($"Restore failed: {failure}");
        fileLog?.Dispose();
        try
        {
            RunHistory.Append(new RunRecord(RunKinds.RestoreJobId, "Restore", RunKinds.Restore, started, DateTime.Now, result.Outcome,
                result.Outcome == RunOutcome.Failed ? result.Error : $"to {where}", result.Bytes, 0, result.Files, result.Errors,
                snapshot?.BackupTime, fileLog is null ? null : logFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        string summary = $"{result.Files:N0} file{(result.Files == 1 ? "" : "s")} ({Format.Bytes(result.Bytes)}) restored to {where}.";
        switch (result.Outcome)
        {
            case RunOutcome.Success:
                App.MainWindow!.ShowInfo(InfoBarSeverity.Success, "Restore complete", summary);
                if (options.Value.Target is { } t) Shell.OpenFolder(t);
                break;
            case RunOutcome.Warning:
                await Ui.MessageAsync("Restore completed with problems",
                    $"{summary}\n{result.Errors:N0} item(s) could not be restored:\n\n" + string.Join("\n", warnings.Take(20))
                    + (warnings.Count > 20 ? "\n…" : ""));
                break;
            case RunOutcome.Cancelled:
                App.MainWindow!.ShowInfo(InfoBarSeverity.Warning, "Restore cancelled", "Files restored so far were kept.");
                break;
            default:
                await Ui.MessageAsync("Restore failed", result.Error ?? "Unknown error.");
                break;
        }
    }

    private void ShowProgress(RestoreProgress p)
    {
        if (p.BytesTotal > 0 || p.FilesTotal > 0)
        {
            RestoreProgress.IsIndeterminate = false;
            RestoreProgress.Value = p.BytesTotal > 0 ? (double)p.BytesDone / p.BytesTotal : (double)p.FilesDone / Math.Max(1, p.FilesTotal);
        }
        SelectionText.Text = $"Restoring {p.FilesDone:N0} of {p.FilesTotal:N0} files · {Format.Bytes(p.BytesDone)} of {Format.Bytes(p.BytesTotal)}"
                             + (p.Errors > 0 ? $" · {p.Errors} problem(s)" : "")
                             + (p.Current is { } c ? $"\n{c}" : "");
    }

    private void OnCancelRestore(object sender, RoutedEventArgs e)
    {
        _restoreCts?.Cancel();
        CancelButton.IsEnabled = false;
        SelectionText.Text = "Cancelling…";
    }

    private void SetPlaceholder(string text)
    {
        PlaceholderText.Text = text;
        Placeholder.Visibility = Visibility.Visible;
    }

    private void ShowError(string message)
    {
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }
}

/// <summary>Asks where to restore to and what to do with existing files.</summary>
internal static class RestoreDialog
{
    public static async Task<(string? Target, OverwriteMode Mode)?> ShowAsync(IReadOnlyList<PxarEntry> items)
    {
        bool hasOriginal = items.All(i => RestoreEngine.OriginalLocation(i.Path) is not null);
        string firstOriginal = RestoreEngine.OriginalLocation(items[0].Path) ?? "";

        var original = new RadioButton
        {
            Content = items.Count == 1 ? $"Original location ({firstOriginal})" : "Original locations",
            GroupName = "where", IsChecked = hasOriginal, IsEnabled = hasOriginal,
        };
        var other = new RadioButton { Content = "Another folder", GroupName = "where", IsChecked = !hasOriginal };
        string suggested = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), $"Restored {DateTime.Now:yyyy-MM-dd HHmm}");
        var folderBox = new TextBox { Text = suggested, MinWidth = 340 };
        var browse = new Button { Content = "Browse…" };
        var folderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(28, 0, 0, 0), Children = { folderBox, browse } };
        var overwrite = new RadioButtons
        {
            Header = "When a file already exists",
            Items = { "Replace it with the backed-up version", "Keep the existing file" },
            SelectedIndex = 0,
        };
        var warn = new InfoBar
        {
            Severity = InfoBarSeverity.Warning, IsClosable = false, IsOpen = hasOriginal,
            Message = "Restoring to the original location replaces the current files with the backed-up versions.",
        };

        void Sync()
        {
            folderRow.Visibility = other.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            warn.IsOpen = original.IsChecked == true && overwrite.SelectedIndex == 0;
        }
        original.Checked += (_, _) => Sync();
        other.Checked += (_, _) => Sync();
        overwrite.SelectionChanged += (_, _) => Sync();
        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker(App.Current.MainWindow!.AppWindow.Id) { CommitButtonText = "Restore here" };
                if (await picker.PickSingleFolderAsync() is { Path: { Length: > 0 } p }) folderBox.Text = p;
            }
            catch (Exception) { }
        };
        Sync();

        var dialog = new ContentDialog
        {
            Title = items.Count == 1 ? $"Restore “{(items[0].Name.Length == 1 ? items[0].Name + ":" : items[0].Name)}”" : $"Restore {items.Count} items",
            PrimaryButtonText = "Restore",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 12, MinWidth = 480,
                Children = { new TextBlock { Text = "Restore to", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] }, original, other, folderRow, overwrite, warn },
            },
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (other.IsChecked == true && !Path.IsPathFullyQualified(folderBox.Text.Trim()))
            {
                args.Cancel = true;
                folderBox.Focus(FocusState.Programmatic);
            }
        };
        if (await Ui.ShowDialogAsync(dialog) != ContentDialogResult.Primary) return null;
        string? target = other.IsChecked == true ? folderBox.Text.Trim() : null;
        return (target, overwrite.SelectedIndex == 1 ? OverwriteMode.SkipExisting : OverwriteMode.Overwrite);
    }
}
