using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Logging;
using Pbs.Core.Protocol;

namespace Pbs.Service;

/// <summary>
/// Reads the free space of every datastore the jobs use, so the app shows it and warns without waiting for a
/// backup: at start-up, every hour, and within a minute after a job gets another destination.
/// </summary>
public sealed class StorageMonitor(ILogger<StorageMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, DateTime> _nextCheck = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try { await CheckAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "Storage check failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        var config = ConfigStore.Load();
        var log = new DelegateJobLog((_, message) => logger.LogDebug("{Message}", message));
        foreach (var store in config.Jobs.GroupBy(j => (j.ServerId, j.Datastore)))
        {
            // The jobs are part of the key: a new job gets its value right away.
            string key = $"{store.Key}|{string.Join(',', store.Select(j => j.Id).Order())}";
            if (_nextCheck.TryGetValue(key, out var next) && DateTime.UtcNow < next) continue;

            StorageSpace? space = null;
            try { space = await StorageSpace.QueryAsync(SecretStore.Endpoint(config, store.First()), log, ct); }
            catch (InvalidOperationException ex) { logger.LogDebug("{Message}", ex.Message); }   // server or secret missing
            _nextCheck[key] = DateTime.UtcNow + (space is null ? RetryInterval : Interval);
            if (space is null) continue;
            foreach (var job in store) JobRunner.UpdateState(job.Id, s => s.Storage = space);
        }
    }
}
