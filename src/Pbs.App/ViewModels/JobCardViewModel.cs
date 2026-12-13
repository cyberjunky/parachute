using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Pbs.App.Helpers;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Ipc;
using Pbs.Core.Logging;

namespace Pbs.App.ViewModels;

/// <summary>A job as shown on Home and in the job list; updated in place on every status poll.</summary>
public sealed partial class JobCardViewModel(Guid id) : ObservableObject
{
    public Guid Id { get; } = id;

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Destination { get; set; } = "";
    [ObservableProperty] public partial string Schedule { get; set; } = "";
    [ObservableProperty] public partial string LastRun { get; set; } = "";
    [ObservableProperty] public partial string NextRun { get; set; } = "";
    [ObservableProperty] public partial string ResultText { get; set; } = "";
    [ObservableProperty] public partial string ResultGlyph { get; set; } = "";
    [ObservableProperty] public partial Brush? ResultBrush { get; set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsQueued { get; set; }
    [ObservableProperty] public partial string? LastError { get; set; }

    public Visibility RunningVisibility => IsRunning || IsQueued ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleVisibility => IsRunning || IsQueued ? Visibility.Collapsed : Visibility.Visible;
    public string RunningText => IsRunning ? "Running" : "Queued";

    partial void OnIsRunningChanged(bool value) => NotifyRunning();
    partial void OnIsQueuedChanged(bool value) => NotifyRunning();

    private void NotifyRunning()
    {
        OnPropertyChanged(nameof(RunningVisibility));
        OnPropertyChanged(nameof(IdleVisibility));
        OnPropertyChanged(nameof(RunningText));
    }

    public void Update(JobConfig job, AppConfig config, ServiceStatus? status)
    {
        Name = job.Name;
        IsEnabled = job.Enabled;
        var server = config.FindServer(job.ServerId);
        Destination = $"{server?.DisplayName ?? "?"} › {job.Datastore}{(string.IsNullOrEmpty(job.Namespace) ? "" : " › " + job.Namespace)}";
        if (status?.Jobs.FirstOrDefault(j => j.JobId == Id)?.State.Storage is { } space) Destination += $" · {space.Describe()}";
        Schedule = job.Enabled ? job.Schedule.Describe() : "Disabled";

        var js = status?.Jobs.FirstOrDefault(j => j.JobId == Id);
        var state = js?.State;
        IsRunning = status?.Active?.JobId == Id;
        IsQueued = status?.Queued.Contains(Id) == true;
        LastRun = Ui.When(state?.LastFinished);
        NextRun = !job.Enabled || job.Schedule.Kind == ScheduleKind.Manual ? "Manual"
            : js?.NextRun is { } n ? Ui.When(n) : status is null ? "Service not running" : "—";
        ResultText = Ui.Outcome(state?.LastOutcome);
        ResultGlyph = Ui.OutcomeGlyph(state?.LastOutcome);
        ResultBrush = Ui.OutcomeBrush(state?.LastOutcome);
        LastError = state?.LastError;
    }
}

/// <summary>The running backup on Home.</summary>
public sealed partial class ActiveRunViewModel : ObservableObject
{
    [ObservableProperty] public partial bool IsVisible { get; set; }
    [ObservableProperty] public partial Guid JobId { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string Phase { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }
    [ObservableProperty] public partial bool IsIndeterminate { get; set; } = true;
    [ObservableProperty] public partial string Stats { get; set; } = "";
    [ObservableProperty] public partial string CurrentItem { get; set; } = "";
    [ObservableProperty] public partial string Elapsed { get; set; } = "";

    public void Update(ActiveRun? run)
    {
        IsVisible = run is not null;
        if (run is null) return;
        var p = run.Progress;
        var elapsed = DateTime.Now - run.Started;
        JobId = run.JobId;
        Title = $"Backing up “{run.JobName}”";
        Phase = p.Fraction is { } f ? $"{p.Phase} · " + (p.TimeFraction is null ? $"about {f:P0}" : $"{f:P0} (estimate)") : p.Phase;
        IsIndeterminate = p.Fraction is null;
        Percent = (p.Fraction ?? 0) * 100;
        Stats = $"{Format.Bytes(p.BytesRead)} read ({Format.Rate(p.BytesRead, elapsed)})  ·  {Format.Bytes(p.BytesUploaded)} uploaded  ·  " +
                $"{p.Files:N0} files" + (p.FilesUnchanged > 0 ? $" ({p.FilesUnchanged:N0} unchanged)" : "") +
                $"  ·  {p.ChunksReused:N0} chunks reused" + (p.Warnings > 0 ? $"  ·  {p.Warnings:N0} warnings" : "");
        CurrentItem = p.CurrentPath ?? run.LastMessage ?? "";
        Elapsed = Format.Duration(elapsed);
    }
}
