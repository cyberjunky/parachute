using Microsoft.UI.Dispatching;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Ipc;

namespace Pbs.App.Services;

/// <summary>
/// Polls the service over the named pipe (every second while the window is visible, every few
/// seconds otherwise) and raises <see cref="Changed"/> on the UI thread.
/// </summary>
public sealed class ServiceMonitor
{
    private readonly DispatcherQueueTimer _timer;
    private bool _busy;
    private Dictionary<Guid, DateTime?> _lastFinished = [];
    private readonly HashSet<Guid> _lowStorage = [];

    public ServiceMonitor(DispatcherQueue dispatcher)
    {
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += async (_, _) => await PollAsync();
    }

    public ServiceStatus? Status { get; private set; }
    public ServiceState State { get; private set; } = ServiceState.Unknown;
    public string? Error { get; private set; }

    public event EventHandler? Changed;

    /// <summary>A run finished (job name, outcome, error).</summary>
    public event EventHandler<(string Job, RunOutcome Outcome, string? Error)>? RunFinished;

    /// <summary>The server's storage became low since the previous check.</summary>
    public event EventHandler<(string Job, string Warning)>? StorageLow;

    public void Start()
    {
        _timer.Start();
        _ = PollAsync();
    }

    public void SetFast(bool fast) => _timer.Interval = TimeSpan.FromSeconds(fast ? 1 : 5);

    public async Task PollAsync()
    {
        if (_busy) return;
#if DEBUG
        if (Program.DemoDirectory is not null)
        {
            State = ServiceState.Running;
            Status = DemoMode.Status();
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }
#endif
        _busy = true;
        try
        {
            State = await Task.Run(ServiceControl.Query);
            if (State == ServiceState.Running)
            {
                var response = await ServiceClient.StatusAsync();
                Status = response.Ok ? response.Status : null;
                Error = response.Ok ? null : response.Error;
                if (Status is not null) DetectFinishedRuns(Status);
            }
            else
            {
                Status = null;
                Error = null;
            }
        }
        catch (Exception ex)
        {
            Status = null;
            Error = ex.Message;
        }
        finally
        {
            _busy = false;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void DetectFinishedRuns(ServiceStatus status)
    {
        var now = status.Jobs.ToDictionary(j => j.JobId, j => j.State.LastFinished);
        var reported = new HashSet<string>();   // jobs on the same datastore give one notification
        foreach (var job in status.Jobs)
        {
            // A run that just failed already says it when the storage is full.
            bool justFailed = job.State.LastOutcome == RunOutcome.Failed
                              && _lastFinished.TryGetValue(job.JobId, out var previous) && previous != job.State.LastFinished;
            if (job.State.Storage?.Warning() is not { } warning) _lowStorage.Remove(job.JobId);
            else if (_lowStorage.Add(job.JobId) && _lastFinished.Count > 0 && !justFailed && reported.Add(warning))
                StorageLow?.Invoke(this, (job.Name, warning));
        }
        if (_lastFinished.Count > 0)
        {
            foreach (var job in status.Jobs)
            {
                if (job.State.LastFinished is { } f && _lastFinished.TryGetValue(job.JobId, out var before) && before != f
                    && job.State.LastOutcome is { } outcome)
                    RunFinished?.Invoke(this, (job.Name, outcome, job.State.LastError));
            }
        }
        _lastFinished = now;
    }

    public async Task<string?> RunAsync(Guid jobId)
    {
        var r = await ServiceClient.RunAsync(jobId);
        await PollAsync();
        return r.Ok ? null : r.Error;
    }

    public async Task<string?> CancelAsync(Guid jobId)
    {
        var r = await ServiceClient.CancelAsync(jobId);
        await PollAsync();
        return r.Ok ? null : r.Error;
    }

    /// <summary>Tells the service to re-read config.json right away.</summary>
    public static async Task NotifyConfigChangedAsync()
    {
        try { await ServiceClient.ReloadAsync(); } catch (Exception) { }
    }
}
