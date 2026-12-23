using Pbs.Core.Config;
using Pbs.Core.Ipc;

namespace Pbs.Service;

/// <summary>
/// Starts jobs at their scheduled times. A slot that passed while the computer was off or the
/// service was stopped runs once on start-up when the job allows catching up.
/// </summary>
public sealed class Scheduler(JobRunner runner, ILogger<Scheduler> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GraceWithoutCatchUp = TimeSpan.FromMinutes(10);

    private AppConfig _config = new();
    private DateTime _configStamp;
    private readonly DateTime _started = DateTime.Now;
    private DateTime _lastLogCleanup;
    /// <summary>Handled slots that could not be saved (a full disk, for example), so that the job does not start again at every check.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTime> _unsavedSlots = new();

    public void Reload() => _configStamp = default;

    public List<JobStatus> Describe()
    {
        var config = LoadConfig();
        var state = StateStore.Load();
        var now = DateTime.Now;
        return config.Jobs.Select(j =>
        {
            var s = state.GetValueOrDefault(j.Id) ?? new JobState();
            DateTime? next = j.Enabled ? NextDue(j, s, now) : null;
            return new JobStatus(j.Id, j.Name, j.Enabled, next is { } n && n < now ? now : next, s);
        }).ToList();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try
            {
                CheckSchedules();
                CleanupLogs();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scheduler check failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void CheckSchedules()
    {
        var config = LoadConfig();
        var state = StateStore.Load();
        var now = DateTime.Now;

        foreach (var job in config.Jobs.Where(j => j.Enabled))
        {
            var s = state.GetValueOrDefault(job.Id) ?? new JobState();
            if (NextDue(job, s, now) is not { } due || due > now) continue;

            bool onTime = now - due < GraceWithoutCatchUp;
            if (onTime || job.Schedule.RunMissed)
                runner.Enqueue(job.Id, onTime ? $"scheduled for {due:g}" : $"missed run of {due:g}");
            else
                logger.LogInformation("Skipping missed run of '{Job}' at {Due}", job.Name, due);

            try
            {
                JobRunner.UpdateState(job.Id, st => st.LastScheduledSlot = now);
                _unsavedSlots.TryRemove(job.Id, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _unsavedSlots[job.Id] = now;
                logger.LogError(ex, "The schedule of '{Job}' could not be saved", job.Name);
            }
        }
    }

    /// <summary>The next slot after the last handled one (or after service start for a new job).</summary>
    private DateTime? NextDue(JobConfig job, JobState s, DateTime now)
    {
        var baseline = s.LastScheduledSlot ?? (s.LastStarted is { } ls && ls > _started.AddDays(-30) ? ls : _started);
        var lastRun = s.LastStarted;
        if (_unsavedSlots.TryGetValue(job.Id, out var slot))
        {
            if (slot > baseline) baseline = slot;
            if (lastRun is null || slot > lastRun) lastRun = slot;
        }
        return job.Schedule.NextAfter(baseline, lastRun);
    }

    private AppConfig LoadConfig()
    {
        var stamp = File.Exists(AppPaths.ConfigFile) ? File.GetLastWriteTimeUtc(AppPaths.ConfigFile) : DateTime.MinValue;
        if (stamp != _configStamp)
        {
            try
            {
                _config = ConfigStore.Load();
                _configStamp = stamp;
                logger.LogInformation("Configuration loaded: {Jobs} job(s), {Servers} server(s)", _config.Jobs.Count, _config.Servers.Count);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Configuration could not be read; keeping the previous one");
            }
        }
        return _config;
    }

    private void CleanupLogs()
    {
        if (DateTime.Now - _lastLogCleanup < TimeSpan.FromHours(12)) return;
        _lastLogCleanup = DateTime.Now;
        int days = Math.Max(7, _config.Settings.LogRetentionDays);
        var cutoff = DateTime.Now.AddDays(-days);
        if (!Directory.Exists(AppPaths.LogsDirectory)) return;
        foreach (var file in Directory.EnumerateFiles(AppPaths.LogsDirectory, "*.log", SearchOption.AllDirectories))
        {
            try { if (File.GetLastWriteTime(file) < cutoff) File.Delete(file); }
            catch (IOException) { }
        }
        foreach (var dir in Directory.EnumerateDirectories(AppPaths.LogsDirectory))
        {
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (IOException) { }
        }
    }
}
