using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pbs.App.Helpers;
using Pbs.App.Services;
using Pbs.App.ViewModels;

namespace Pbs.App.Views;

public sealed partial class HomePage : Page
{
    public ObservableCollection<JobCardViewModel> Jobs { get; } = [];
    public ActiveRunViewModel Active { get; } = new();

    public HomePage()
    {
        InitializeComponent();
    }

    private static App App => App.Current;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        App.ReloadConfig();
        App.Monitor.Changed += OnStatusChanged;
        App.Updates.Changed += OnStatusChanged;
        Refresh();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        App.Monitor.Changed -= OnStatusChanged;
        App.Updates.Changed -= OnStatusChanged;
    }

    private void OnStatusChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        var config = App.Config;
        var monitor = App.Monitor;
        var status = monitor.Status;

        // Jobs: update in place to avoid flicker.
        var ids = config.Jobs.Select(j => j.Id).ToList();
        for (int i = Jobs.Count - 1; i >= 0; i--)
            if (!ids.Contains(Jobs[i].Id)) Jobs.RemoveAt(i);
        for (int i = 0; i < config.Jobs.Count; i++)
        {
            var job = config.Jobs[i];
            var vm = Jobs.FirstOrDefault(j => j.Id == job.Id);
            if (vm is null) Jobs.Insert(Math.Min(i, Jobs.Count), vm = new JobCardViewModel(job.Id));
            vm.Update(job, config, status);
        }
        Active.Update(status?.Active);

        // Storage as of the last check; jobs on the same datastore share one line, the most recent.
        var low = config.Jobs
            .Select(j => (Job: j, Space: status?.Jobs.FirstOrDefault(s => s.JobId == j.Id)?.State.Storage))
            .Where(x => x.Space is not null)
            .GroupBy(x => (x.Job.ServerId, x.Job.Datastore))
            .Select(g => g.MaxBy(x => x.Space!.Checked))
            .Where(x => x.Space!.Warning() is not null).ToList();
        StorageInfo.IsOpen = low.Count > 0;
        if (low.Count > 0)
        {
            bool full = low.Any(x => x.Space!.IsFull());
            StorageInfo.Severity = full ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
            StorageInfo.Title = full ? "The backup server's storage is full" : "The backup server is running out of space";
            StorageInfo.Message = string.Join("\n", low.Select(x =>
                    $"{config.FindServer(x.Job.ServerId)?.DisplayName ?? "?"} › {x.Job.Datastore}: {x.Space!.Warning()} Checked {Ui.When(x.Space.Checked)}."))
                + "\nRemove old snapshots on the server, then run garbage collection there.";
        }

        UpdateInfo.IsOpen = App.Updates.ShowOnHome;
        if (App.Updates.Available is { } update)
        {
            UpdateInfo.Title = $"Parachute {update} is available";
            UpdateInfo.Message = $"This computer has version {Updater.Current}.";
        }

        // Service status.
        ServiceInfo.IsOpen = true;
        ServiceAction.Visibility = Visibility.Visible;
        switch (monitor.State)
        {
            case ServiceState.NotInstalled:
                ServiceInfo.Severity = InfoBarSeverity.Warning;
                ServiceInfo.Title = "Backup service not installed";
                // Windows registers the service when the package is installed by an administrator.
                ServiceInfo.Message = "Windows installs it with the Parachute package, but only when an administrator installs the package. Install the package again as an administrator.";
                ServiceAction.Visibility = Visibility.Collapsed;
                break;
            case ServiceState.Stopped:
                ServiceInfo.Severity = InfoBarSeverity.Warning;
                ServiceInfo.Title = "Backup service stopped";
                ServiceInfo.Message = "No scheduled backups will run until it is started.";
                ServiceAction.Content = "Start service";
                break;
            case ServiceState.Running when monitor.Error is not null:
                ServiceInfo.Severity = InfoBarSeverity.Error;
                ServiceInfo.Title = "Cannot reach the backup service";
                ServiceInfo.Message = monitor.Error;
                ServiceAction.Visibility = Visibility.Collapsed;
                break;
            case ServiceState.Running:
                ServiceInfo.Severity = InfoBarSeverity.Success;
                ServiceInfo.Title = "Backup service running";
                ServiceInfo.Message = status is null ? "" : $"Version {status.Version} · running since {Ui.When(status.Started)}";
                ServiceAction.Visibility = Visibility.Collapsed;
                break;
            default:
                ServiceInfo.Severity = InfoBarSeverity.Informational;
                ServiceInfo.Title = "Backup service";
                ServiceInfo.Message = monitor.State.ToString();
                ServiceAction.Visibility = Visibility.Collapsed;
                break;
        }

        // Summary line and empty state.
        int failing = Jobs.Count(j => j.ResultText == "Failed");
        Summary.Text = config.Jobs.Count == 0 ? "Back up this computer to Proxmox Backup Server."
            : failing > 0 ? $"{failing} job(s) failed on their last run."
            : $"{config.Jobs.Count} backup job(s) configured.";

        EmptyState.Visibility = config.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (config.Servers.Count == 0)
        {
            EmptyTitle.Text = "Connect a backup server";
            EmptyText.Text = "Add your Proxmox Backup Server with an API token, then create a backup job.";
            EmptyAction.Content = "Add server";
        }
        else
        {
            EmptyTitle.Text = "Create your first backup job";
            EmptyText.Text = "Choose folders or drives, where to store them and when to back up.";
            EmptyAction.Content = "Create backup job";
        }
    }

    private async void OnServiceAction(object sender, RoutedEventArgs e)
    {
        ServiceAction.IsEnabled = false;
        try
        {
            await App.EnsureServiceRunningAsync(await Task.Run(ServiceControl.Query));
        }
        catch (Exception ex)
        {
            await Ui.MessageAsync("Service", ex.Message);
        }
        finally
        {
            ServiceAction.IsEnabled = true;
            await App.Monitor.PollAsync();
        }
    }

    private async void OnShowUpdate(object sender, RoutedEventArgs e) => await App.Updates.CheckAndShowAsync();

    private void OnUpdateInfoClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (args.Reason == InfoBarCloseReason.CloseButton) App.Updates.Dismiss();
    }

    private async void OnRunJob(object sender, RoutedEventArgs e)
    {
        await App.RunJobAsync((Guid)((Button)sender).Tag);
    }

    private async void OnCancelActive(object sender, RoutedEventArgs e)
    {
        if (await Ui.ConfirmAsync("Cancel backup?", "The unfinished snapshot is discarded on the server. The next backup starts over, reusing data that was already uploaded.", "Cancel backup", destructive: true))
            await App.Monitor.CancelAsync(Active.JobId);
    }

    private void OnManageJobs(object sender, RoutedEventArgs e) => App.MainWindow!.Navigate("jobs");

    private void OnEmptyAction(object sender, RoutedEventArgs e)
    {
        if (App.Config.Servers.Count == 0) App.MainWindow!.Navigate("servers", "add");
        else App.MainWindow!.NavigateTo(typeof(JobEditorPage), null);
    }
}
