using Pbs.Core.Logging;
using Pbs.Core.Protocol;

namespace Pbs.Core.Backup;

/// <summary>
/// Free space of a datastore. <paramref name="FullDate"/> is the server's own forecast (Unix time, from
/// last month's usage); null when it has too little history or when usage is not growing.
/// </summary>
public sealed record StorageSpace(long Total, long Avail, long? FullDate, DateTime Checked)
{
    private const double LowShare = 0.10;
    /// <summary>
    /// The forecast extends recent growth: after one large first backup it says "full in days", while the next ones
    /// only add what changed. It counts only when there is not much room left either.
    /// </summary>
    private const double ForecastShare = 0.20;
    private const long MaxReserve = 1L << 30;
    private static readonly TimeSpan ForecastWarning = TimeSpan.FromDays(14);

    /// <summary>
    /// Less than 1% (at most 1 GB) left. Backups stop here instead of using the last bytes: a datastore that
    /// is completely full also breaks other backups and can keep the server from cleaning up.
    /// </summary>
    public bool IsFull() => Avail < Math.Min(Total / 100, MaxReserve);

    public string Describe() => $"{Format.Bytes(Avail)} free of {Format.Bytes(Total)}";

    /// <summary>Why the user should make room, or null when there is enough.</summary>
    public string? Warning()
    {
        DateTime? full = FullDate is { } t ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime : null;
        bool soon = Avail < Total * ForecastShare && full is { } f && f > Checked && f - Checked < ForecastWarning;
        if (IsFull()) return $"The storage is full: {Describe()}.";
        if (Avail < Total * LowShare || soon)
            return $"{Describe()}." + (soon ? $" At the current rate it is full around {full:d}." : "");
        return null;
    }

    /// <summary>True for the server's answer when it cannot write because its disk or quota is used up.</summary>
    public static bool IsFullError(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is PbsException { Message: var m }
                && (m.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("Disk quota exceeded", StringComparison.OrdinalIgnoreCase)))
                return true;
        return false;
    }

    /// <summary>Asks the server; null when it does not tell (missing rights, or no answer). Never fails a backup.</summary>
    public static async Task<StorageSpace?> QueryAsync(PbsEndpoint ep, IJobLog log, CancellationToken ct)
    {
        try
        {
            using var api = new PbsApiClient(ep, TimeSpan.FromSeconds(20));
            var status = await api.GetDatastoreStatusAsync(ep.Datastore, ct);
            if (status.Total <= 0) return null;   // the server answers zeros when the token may not see the usage
            long? fullDate = null;
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var usage = (await api.ListDatastoreUsageAsync(ct)).FirstOrDefault(u => u.Store == ep.Datastore);
                // A date in the past means that usage is shrinking or stable; one far ahead says nothing.
                if (usage?.EstimatedFullDate is { } date && date > now && date < now + 10L * 365 * 86400) fullDate = date;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.Debug($"No storage forecast: {ex.Message}"); }
            return new StorageSpace(status.Total, status.Avail, fullDate, DateTime.Now);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.Debug($"The server's free space could not be read: {ex.Message}");
            return null;
        }
    }
}

/// <summary>Checks the server's free space while a backup uploads, and stops the upload before the storage is full.</summary>
internal sealed class StorageWatch : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly PbsEndpoint _endpoint;
    private readonly IJobLog _log;
    private readonly CancellationTokenSource _upload;
    private readonly CancellationTokenSource _polling;
    private readonly Task _loop;
    private volatile bool _stoppedUpload;

    private StorageWatch(PbsEndpoint endpoint, IJobLog log, StorageSpace? space, CancellationToken ct)
    {
        _endpoint = endpoint;
        _log = log;
        Space = space;
        _upload = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _polling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Without an answer the first time there will be none later either (missing rights).
        _loop = space is null ? Task.CompletedTask : Task.Run(PollAsync, CancellationToken.None);
    }

    /// <summary>The last answer of the server.</summary>
    public StorageSpace? Space { get; private set; }
    /// <summary>For the upload: cancelled with the job, or when the storage is nearly full.</summary>
    public CancellationToken UploadToken => _upload.Token;
    public bool StoppedUpload => _stoppedUpload;

    public static async Task<StorageWatch> StartAsync(PbsEndpoint endpoint, IJobLog log, CancellationToken ct)
    {
        var space = await StorageSpace.QueryAsync(endpoint, log, ct);
        if (space?.Warning() is { } warning) log.Warning($"Server storage is low: {warning}");
        else if (space is not null) log.Info($"Server storage: {space.Describe()}");
        return new StorageWatch(endpoint, log, space, ct);
    }

    private async Task PollAsync()
    {
        bool warned = Space?.Warning() is not null;
        try
        {
            while (Space?.IsFull() != true)
            {
                await Task.Delay(Interval, _polling.Token);
                if (await StorageSpace.QueryAsync(_endpoint, _log, _polling.Token) is not { } space) continue;
                Space = space;
                if (warned || space.Warning() is not { } warning) continue;
                warned = true;
                _log.Warning($"Server storage is getting low: {warning}");
            }
            _stoppedUpload = true;
            _upload.Cancel();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Ends the checks; after this the upload token is no longer cancelled by them.</summary>
    public async Task StopAsync()
    {
        _polling.Cancel();
        await _loop;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _polling.Dispose();
        _upload.Dispose();
    }
}
