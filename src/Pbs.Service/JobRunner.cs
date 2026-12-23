using System.Threading.Channels;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Ipc;
using Pbs.Core.Logging;
using Pbs.Core.Native;
using Pbs.Core.Protocol;
using CoreLogLevel = Pbs.Core.Logging.LogLevel;

namespace Pbs.Service;

/// <summary>Runs backup jobs one at a time from a queue and publishes live status.</summary>
public sealed class JobRunner(ILogger<JobRunner> logger) : BackgroundService
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _queued = [];
    private ActiveRun? _active;
    private CancellationTokenSource? _activeCts;

    public DateTime Started { get; } = DateTime.Now;

    /// <summary>Queues a job unless it is already queued or running.</summary>
    public bool Enqueue(Guid jobId, string reason)
    {
        lock (_lock)
        {
            if (_active?.JobId == jobId || !_queued.Add(jobId)) return false;
        }
        logger.LogInformation("Queued job {JobId} ({Reason})", jobId, reason);
        _queue.Writer.TryWrite(jobId);
        return true;
    }

    public bool Cancel(Guid jobId)
    {
        lock (_lock)
        {
            if (_queued.Remove(jobId)) return true;
            if (_active?.JobId == jobId) { _activeCts?.Cancel(); return true; }
        }
        return false;
    }

    public (ActiveRun? Active, List<Guid> Queued) Snapshot()
    {
        lock (_lock) return (_active, [.. _queued]);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A damaged configuration must not stop the service: the app has to be able to show and repair it.
        try { ApplyLogRetention(ConfigStore.Load().Settings.LogRetentionDays); }
        catch (Exception ex) { logger.LogError(ex, "The configuration could not be read"); }
        await foreach (var jobId in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            lock (_lock)
            {
                if (!_queued.Remove(jobId)) continue;   // cancelled while queued
            }
            try
            {
                await RunJobAsync(jobId, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Unexpected failure running job {JobId}", jobId);
            }
            finally
            {
                // Always: a job that still counts as running is never started again.
                lock (_lock)
                {
                    _active = null;
                    _activeCts = null;
                }
            }
        }
    }

    private async Task RunJobAsync(Guid jobId, CancellationToken stoppingToken)
    {
        var config = ConfigStore.Load();
        var job = config.FindJob(jobId);
        if (job is null)
        {
            logger.LogWarning("Job {JobId} no longer exists", jobId);
            return;
        }

        string logFile = Path.Combine(AppPaths.LogsDirectory, DateTime.Now.ToString("yyyy-MM"),
            $"{SafeFileName(job.Name)}_{DateTime.Now:yyyyMMdd-HHmmss}.log");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var started = DateTime.Now;
        string? lastMessage = null;

        var stats = new BackupProgress("Starting", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);
        lock (_lock)
        {
            _active = new ActiveRun(job.Id, job.Name, started, stats, null);
            _activeCts = cts;
        }
        void Listen(CoreLogLevel level, string msg)
        {
            if (level >= CoreLogLevel.Info) lastMessage = msg;
        }
        // Problems with the log or the state file (a full disk, for example) are reported, but the backup still runs.
        FileJobLog? file = null;
        try { file = new FileJobLog(logFile, Listen) { Detailed = config.Settings.DetailedLogs }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The log of backup job '{Job}' could not be created", job.Name);
        }
        Record(job, () => UpdateState(job.Id, s => { s.LastStarted = started; s.LastLogFile = file?.Path; }));

        BackupResult result;
        using (file)
        {
            IJobLog log = file ?? (IJobLog)new DelegateJobLog(Listen);
            log.Info($"Job '{job.Name}' started by Parachute service {Version}");
            try
            {
                var endpoint = SecretStore.Endpoint(config, job);
                var request = new BackupRequest(endpoint, job.BackupId, job.Sources, job.Excludes,
                    job.UseVss, job.UseDefaultExcludes, job.Retention, Math.Clamp(config.Settings.UploadConcurrency, 1, 32),
                    job.ReuseUnchangedFiles, job.VerifyAfterBackup, UploadThrottle.FromMegabits(config.Settings.UploadLimitMbps),
                    StateStore.Load().GetValueOrDefault(job.Id)?.VerifyRate,
                    KeyStore.ForBackup(config.Settings));
                void Publish(BackupProgress p)
                {
                    lock (_lock)
                        if (_active?.JobId == job.Id) _active = _active with { Progress = p, LastMessage = lastMessage };
                }

                int attempt = 1, lockedTries = 0;
                while (true)
                {
                    // Not held while waiting for the server, so the PC can go to standby then.
                    using (new KeepAwake($"Backup job '{job.Name}' is running"))
                        result = await BackupEngine.RunAsync(request, log, Publish, cts.Token);
                    if (!result.CanRetry) break;

                    if (result.GroupLocked)
                    {
                        // Does not count as an attempt: the server only needs time to notice that a session was cut off.
                        if (++lockedTries > MaxLockedTries)
                        {
                            log.Error($"Backup failed: {result.Error}. Waited {MaxLockedTries} minutes for it to end");
                            break;
                        }
                        if (lockedTries == 1) log.Info("The server still has an earlier session of this backup open; waiting until it ends");
                        Publish(stats with { Phase = "Waiting for an earlier session to end on the server" });
                        await Task.Delay(TimeSpan.FromMinutes(1), cts.Token);
                        continue;
                    }

                    if (attempt == MaxAttempts) break;
                    attempt++;
                    log.Info($"The connection failed; trying again when the backup server can be reached (attempt {attempt} of {MaxAttempts})");
                    Publish(stats with { Phase = "Waiting for the backup server" });
                    if (!await WaitForServerAsync(endpoint, cts.Token))
                    {
                        log.Warning("The backup server could not be reached for an hour; giving up until the next scheduled run");
                        break;
                    }
                }
                result = result with { Started = started };
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                log.Warning("Backup cancelled while waiting to try again");
                result = new BackupResult(RunOutcome.Cancelled, started, DateTimeOffset.Now, null, stats, "Cancelled");
            }
            catch (Exception ex)
            {
                log.Error(ex.Message);
                result = new BackupResult(RunOutcome.Failed, started, DateTimeOffset.Now, null, stats, ex.Message);
            }
            var elapsed = result.Finished - result.Started;
            log.Info($"Finished: {result.Outcome} after {Format.Duration(elapsed)}; read {Format.Bytes(result.Final.BytesRead)} " +
                     $"({Format.Rate(result.Final.BytesRead, elapsed)}), uploaded {Format.Bytes(result.Final.BytesUploaded)}");
        }

        Record(job, () => UpdateState(job.Id, s =>
        {
            s.LastFinished = result.Finished.LocalDateTime;
            s.LastOutcome = result.Outcome;
            s.LastError = result.Error;
            if (result.VerifyRate is { } rate) s.VerifyRate = rate;
            if (result.Storage is { } storage) s.Storage = storage;
            if (result.SnapshotTime is { } t) s.LastSnapshotTime = t;
            if (result.Outcome is RunOutcome.Success or RunOutcome.Warning) s.LastSuccess = result.Finished.LocalDateTime;
        }));
        Record(job, () => RunHistory.Append(new RunRecord(job.Id, job.Name, "Backup", started, result.Finished.LocalDateTime, result.Outcome,
            result.Error, result.Final.BytesRead, result.Final.BytesUploaded, result.Final.Files, result.Final.Warnings,
            result.SnapshotTime, file?.Path)));
        ApplyLogRetention(config.Settings.LogRetentionDays);

        // Event Log entries let monitoring tools pick up failures (Application log, source "Parachute").
        switch (result.Outcome)
        {
            case RunOutcome.Success:
                logger.LogInformation("Backup job '{Job}' completed: {Files} files, {Uploaded} uploaded", job.Name, result.Final.Files, Format.Bytes(result.Final.BytesUploaded));
                break;
            case RunOutcome.Warning:
                logger.LogWarning("Backup job '{Job}' completed with {Warnings} warning(s). Log: {Log}", job.Name, result.Final.Warnings, logFile);
                break;
            case RunOutcome.Cancelled:
                logger.LogWarning("Backup job '{Job}' was cancelled", job.Name);
                break;
            default:
                logger.LogError("Backup job '{Job}' failed: {Error}. Log: {Log}", job.Name, result.Error, logFile);
                break;
        }
    }

    /// <summary>Saves something about a run. When that fails, the run itself still counts.</summary>
    private void Record(JobConfig job, Action save)
    {
        try { save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The state of backup job '{Job}' could not be saved", job.Name);
        }
    }

    private const int MaxAttempts = 5;
    private const int MaxLockedTries = 60;   // one per minute

    /// <summary>
    /// Waits until the server accepts connections, or returns false after about an hour. Counted in
    /// tries, not clock time, so hours in standby do not use up the wait.
    /// </summary>
    private static async Task<bool> WaitForServerAsync(PbsEndpoint endpoint, CancellationToken ct)
    {
        for (int i = 0; i < 120; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            if (await ConnectionFailure.IsReachableAsync(endpoint, ct)) return true;
        }
        return false;
    }

    /// <summary>Removes runs and logs older than Settings → Keep run logs for (days).</summary>
    private void ApplyLogRetention(int days)
    {
        try
        {
            int removed = RunHistory.ApplyRetention(Math.Clamp(days, 7, 3650));
            if (removed > 0) logger.LogInformation("Removed {Count} run(s) older than {Days} days from the history", removed, days);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Old runs and logs could not be cleaned up");
        }
    }

    private static readonly Lock StateLock = new();

    public static void UpdateState(Guid jobId, Action<JobState> update)
    {
        lock (StateLock)
        {
            var all = StateStore.Load();
            if (!all.TryGetValue(jobId, out var s)) all[jobId] = s = new JobState();
            update(s);
            StateStore.Save(all);
        }
    }

    public static string Version =>
        typeof(JobRunner).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string([.. name.Select(c => invalid.Contains(c) ? '_' : c)]).Trim();
        return s.Length == 0 ? "job" : s;
    }
}
