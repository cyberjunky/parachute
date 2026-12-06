using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Pbs.App.Helpers;
using Pbs.App.Services;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Logging;

namespace Pbs.App.Views;

public sealed class RunItem(RunRecord r)
{
    public RunRecord Record => r;
    public string Glyph => Ui.OutcomeGlyph(r.Outcome);
    public Brush Brush => Ui.OutcomeBrush(r.Outcome);
    public string Title => $"{r.JobName} · {Ui.Outcome(r.Outcome)}";
    public string Detail => r.Outcome is RunOutcome.Failed && r.Error is { } e
        ? e
        : r.Kind == RunKinds.Restore
        ? $"{r.Files:N0} files · {Format.Bytes(r.BytesRead)} restored"
          + (r.Warnings > 0 ? $" · {r.Warnings:N0} item(s) not restored" : "")
          + (r.Error is { } where && r.Outcome is not RunOutcome.Failed ? $" · {where}" : "")
        : $"{r.Files:N0} files · {Format.Bytes(r.BytesRead)} read · {Format.Bytes(r.BytesUploaded)} uploaded"
          + (r.Warnings > 0 ? $" · {r.Warnings:N0} warning(s)" : "")
          + (r.Error is { } err && r.Outcome is not RunOutcome.Failed ? $" · {err}" : "");
    public string When => Ui.When(r.Started);
    public string Duration => Format.Duration(r.Finished - r.Started);
}

public sealed partial class ActivityPage : Page
{
    private List<RunRecord> _all = [];

    public ActivityPage() => InitializeComponent();

    private static App App => App.Current;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        App.ReloadConfig();
        Load(e.Parameter as Guid?);
    }

    private void Load(Guid? select = null)
    {
        try { _all = RunHistory.Read(1000); }
        catch (Exception ex) { _all = []; App.MainWindow!.ShowError("History could not be read", ex.Message); }

        var current = select ?? (Filter.SelectedItem as ComboBoxItem)?.Tag as Guid?;
        Filter.Items.Clear();
        Filter.Items.Add(new ComboBoxItem { Content = "All jobs", Tag = null });
        foreach (var (id, name) in _all.Select(r => (r.JobId, r.JobName))
                     .Concat(App.Config.Jobs.Select(j => (j.Id, j.Name)))
                     .DistinctBy(x => x.Item1))
        {
            string label = App.Config.FindJob(id)?.Name ?? name;
            Filter.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        }
        Filter.SelectedItem = Filter.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (Guid?)i.Tag == current) ?? Filter.Items[0];
        Apply();
    }

    private void Apply()
    {
        var id = (Filter.SelectedItem as ComboBoxItem)?.Tag as Guid?;
        var items = _all.Where(r => id is null || r.JobId == id).Select(r => new RunItem(r)).ToList();
        Runs.ItemsSource = items;
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = items.Count > 0;
        ClearAllItem.Text = id is null ? "All runs" : $"All runs of “{(Filter.SelectedItem as ComboBoxItem)?.Content}”";
    }

    /// <summary>Removes runs (of the job chosen in the filter, or of all jobs) and their log files.</summary>
    private async void OnClear(object sender, RoutedEventArgs e)
    {
        int days = int.Parse((string)((FrameworkElement)sender).Tag);
        var job = (Filter.SelectedItem as ComboBoxItem)?.Tag as Guid?;
        string jobName = job is null ? "all jobs" : $"“{(Filter.SelectedItem as ComboBoxItem)?.Content}”";
        var cutoff = DateTime.Now.AddDays(-days);
        bool Matches(RunRecord r) => (job is null || r.JobId == job) && (days == 0 || r.Finished < cutoff);

        int count = _all.Count(Matches);
        if (count == 0)
        {
            await Ui.MessageAsync("Nothing to clear", days == 0 ? "There are no runs to remove." : $"No runs of {jobName} are older than {days} days.");
            return;
        }
        string what = days == 0 ? $"all {count:N0} run(s) of {jobName}" : $"{count:N0} run(s) of {jobName} older than {days} days";
        if (!await Ui.ConfirmAsync("Clear activity",
                $"Remove {what} and their logs from this PC? Snapshots on the backup server are not affected.",
                "Remove", destructive: true))
            return;

        try
        {
            int removed = await Task.Run(() => RunHistory.Remove(Matches));
            App.MainWindow!.ShowInfo($"Removed {removed:N0} run(s).");
        }
        catch (Exception ex)
        {
            App.MainWindow!.ShowError("Activity could not be cleared", ex.Message);
        }
        Load(job);
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e) => Apply();

    private void OnRefresh(object sender, RoutedEventArgs e) => Load();

    private void OnOpenLogsFolder(object sender, RoutedEventArgs e)
    {
        Shell.OpenLog(AppPaths.LogsDirectory);
    }

    private async void OnRunClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not RunItem { Record: var r }) return;
        if (r.LogFile is { } log && File.Exists(log)) Shell.OpenLog(log);
        else await Ui.MessageAsync("Log not available", "The log for this run was removed by the log clean-up, or it was never written.");
    }
}
