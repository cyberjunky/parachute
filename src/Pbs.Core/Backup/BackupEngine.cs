using Pbs.Core.Formats;
using Pbs.Core.Logging;
using Pbs.Core.Native;
using Pbs.Core.Protocol;
using Pbs.Core.Pxar;
using Pbs.Core.Restore;

namespace Pbs.Core.Backup;

public sealed record RetentionPolicy(
    int? KeepLast = null,
    int? KeepHourly = null,
    int? KeepDaily = null,
    int? KeepWeekly = null,
    int? KeepMonthly = null,
    int? KeepYearly = null)
{
    public bool IsEmpty => KeepLast is null && KeepHourly is null && KeepDaily is null
                           && KeepWeekly is null && KeepMonthly is null && KeepYearly is null;
}

public sealed record BackupRequest(
    PbsEndpoint Endpoint,
    string BackupId,
    IReadOnlyList<string> Sources,
    IReadOnlyList<string> Excludes,
    bool UseVss = true,
    bool UseDefaultExcludes = true,
    RetentionPolicy? Retention = null,
    int UploadConcurrency = 6,
    bool ReuseUnchangedFiles = true,
    bool VerifyAfterBackup = false,
    UploadThrottle? Throttle = null,
    double? VerifyRate = null,    // bytes/s of the previous verification, to estimate the progress of the next
    CryptKey? Key = null);        // encrypts the snapshot

public enum RunOutcome { Success, Warning, Failed, Cancelled }

public sealed record BackupResult(
    RunOutcome Outcome,
    DateTimeOffset Started,
    DateTimeOffset Finished,
    long? SnapshotTime,
    BackupProgress Final,
    string? Error,
    bool CanRetry = false,
    bool GroupLocked = false,
    double? VerifyRate = null,
    StorageSpace? Storage = null);

/// <summary>
/// Writes one snapshot as a split pxar archive, the format of proxmox-backup-client's "metadata"
/// change-detection mode (PBS 3.2+): files.mpxar.didx holds the folder tree and file metadata,
/// files.ppxar.didx the file contents. Files whose size, time and attributes match the previous
/// snapshot are not read again: their payload chunks are referenced from that snapshot.
/// </summary>
public static class BackupEngine
{
    public const string MetadataArchiveName = "files.mpxar.didx";
    public const string PayloadArchiveName = "files.ppxar.didx";
    /// <summary>Single-archive format written by earlier versions of this client (still readable).</summary>
    public const string ArchiveName = "files.pxar.didx";

    public static async Task<BackupResult> RunAsync(
        BackupRequest request, IJobLog log, Action<BackupProgress>? onProgress, CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        var stats = new BackupStats();
        string phase = "Preparing";
        using var progressTimer = new Timer(_ => onProgress?.Invoke(stats.Snapshot(phase)), null, 500, 500);
        void Phase(string p) { phase = p; log.Info(p); onProgress?.Invoke(stats.Snapshot(p)); }

        ShadowCopySet? vss = null;
        PreviousArchive? previous = null;
        StorageWatch? storage = null;
        long? snapshotTime = null;
        try
        {
            var tree = SourceTree.Build(request.Sources);
            var included = tree.IncludedPaths().ToList();
            if (included.Count == 0) throw new InvalidOperationException("The job has no sources.");
            var missing = included.Where(p => !Path.Exists(p)).ToList();
            foreach (var m in missing) { log.Warning($"Source not found: {m}"); stats.AddWarning(); }
            if (missing.Count == included.Count) throw new DirectoryNotFoundException("None of the job's sources exist.");

            log.Info($"Sources: {string.Join(", ", included)}");
            Win32.EnableBackupPrivileges();

            var filter = new ExcludeFilter(request.Excludes, request.UseDefaultExcludes, request.UseDefaultExcludes);
            log.Info($"{filter.Count} exclusion rules active");
            using (var account = System.Security.Principal.WindowsIdentity.GetCurrent())
                foreach (var line in request.Excludes.Where(l => account.IsSystem && ExcludeFilter.UsesUserVariable(l)))
                    log.Warning($"The exclusion {line.Trim()} does not work in the backup service, because it depends on who is signed in. Open the job and save it to correct this");

            // Connect before creating shadow copies: a wrong secret or missing permission fails in a second.
            Phase("Connecting to backup server");
            var backupTime = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await using var session = await BackupWriterSession.StartAsync(request.Endpoint, request.BackupId, backupTime, ct);
            snapshotTime = session.BackupTime;
            log.Info($"Started snapshot host/{request.BackupId}/{backupTime.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} on {request.Endpoint}");
            if (request.Throttle is { } throttle)
                log.Info($"Upload limited to {throttle.BytesPerSecond * 8 / 1_000_000.0:0.#} Mbit/s");

            if (request.Key is { } used) log.Info($"Encrypting with key {CryptKey.ShortFingerprint(used.Fingerprint)}");

            storage = await StorageWatch.StartAsync(request.Endpoint, log, ct);
            if (storage.Space?.IsFull() == true) throw new IOException("The backup server's storage is full.");

            // The previous snapshot's indexes make its chunks known to this session (no re-upload).
            var chunks = new SessionChunks();
            var prevManifest = await session.DownloadPreviousManifestAsync(ct);
            string? unusable = prevManifest is null ? null : WhyNotReusable(prevManifest, request.Key);
            async Task<DynamicIndex?> PreviousIndexAsync(string name)
            {
                if (prevManifest is null || unusable is not null || !prevManifest.Files.Any(f => f.Filename == name)) return null;
                if (await session.DownloadPreviousIndexAsync(name, ct) is not { } index) return null;
                try { prevManifest.VerifyIndex(name, index); return index; }
                catch (InvalidDataException ex) { log.Warning($"Previous snapshot: {ex.Message}"); return null; }
            }
            var prevPayload = await PreviousIndexAsync(PayloadArchiveName);
            var prevMetadata = await PreviousIndexAsync(MetadataArchiveName);
            foreach (var index in new[] { prevPayload, prevMetadata })
                if (index is not null)
                    for (int i = 0; i < index.Count; i++) chunks.AddKnown(index.DigestHex(i));

            if (prevPayload is not null && prevMetadata is not null)
            {
                stats.EstimatedTotal = prevPayload.Size;
                if (request.ReuseUnchangedFiles)
                    previous = await PreviousArchive.OpenAsync(request.Endpoint, session, request.BackupId, prevManifest!, request.Key, prevPayload, log, ct);
                if (previous is null)
                    log.Info("Reading all files (unchanged data is still not uploaded again)");
            }
            else if (unusable is not null)
            {
                log.Info($"The previous snapshot cannot be built on, because {unusable}: this run reads and uploads everything");
            }
            else if (await PreviousIndexAsync(ArchiveName) is { } legacy)
            {
                for (int i = 0; i < legacy.Count; i++) chunks.AddKnown(legacy.DigestHex(i));
                stats.EstimatedTotal = legacy.Size;
                log.Info("The previous snapshot uses the single-archive format: all files are read once more; " +
                         "from the next run on, unchanged files are skipped");
            }
            else
            {
                log.Info("No previous snapshot in this group: all data will be uploaded");
            }

            Func<string, string> map = p => p;
            if (request.UseVss)
            {
                Phase("Creating shadow copies");
                try
                {
                    vss = ShadowCopySet.Create(tree.Volumes(), log.Info, ct);
                    var shadow = vss;
                    map = shadow.MapPath;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    log.Warning($"Volume Shadow Copy unavailable, backing up live files instead: {ex.Message}");
                    stats.AddWarning();
                }
            }

            await using var metadata = await ChunkStream.CreateAsync(session, chunks, stats, MetadataArchiveName, 2, request.Throttle, request.Key, storage.UploadToken);
            await using var payload = await ChunkStream.CreateAsync(session, chunks, stats, PayloadArchiveName, request.UploadConcurrency, request.Throttle, request.Key, storage.UploadToken);

            Phase("Backing up files");
            var walker = new ArchiveWalker(metadata, payload, previous, filter, map, stats, log, storage.UploadToken);
            await Task.Factory.StartNew(() => walker.Run(tree), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await storage.StopAsync();   // from here on little is written: let the snapshot finish
            storage.UploadToken.ThrowIfCancellationRequested();

            stats.CurrentPath = null;
            Phase("Finishing upload");
            // Same order as proxmox-backup-client: payload archive first.
            var files = new List<ManifestFile> { await payload.CloseAsync(), await metadata.CloseAsync() };
            await session.UploadManifestAsync(files, request.Key, ct);
            await session.FinishAsync(ct);
            vss?.Complete();
            log.Info($"Snapshot committed: {Format.Bytes((long)files[0].Size)} of file data, " +
                     $"{Format.Bytes(stats.BytesUploaded)} uploaded ({stats.ChunksNew:N0} new, {stats.ChunksReused:N0} reused chunks)");
            if (previous is not null)
                log.Info($"{stats.FilesUnchanged:N0} unchanged files ({Format.Bytes(stats.BytesUnchanged)}) were not read again; " +
                         $"{stats.Files - stats.FilesUnchanged:N0} files read");
            if (stats.Links > 0)
                log.Info($"{stats.Links:N0} links skipped: what they point to is only backed up where it really is");

            // End both sessions now: on the server they lock the previous snapshot, so retention could not remove it.
            if (previous is not null) await previous.DisposeAsync();
            await session.DisposeAsync();

            // The upload is done: no percentage from here on, the server does not report any.
            stats.EstimatedTotal = 0;
            double? verifyRate = null;
            bool verifyFailed = false;
            long snapshotSize = files.Sum(f => (long)f.Size);
            if (request.VerifyAfterBackup)
            {
                Phase("Backup saved, server is verifying");
                if (request.VerifyRate is > 0 and var rate) stats.EstimateByTime(TimeSpan.FromSeconds(snapshotSize / rate));
                var (failed, took) = await VerifyAsync(request, session.BackupTime, log, stats, ct);
                verifyFailed = failed;
                if (took is { TotalSeconds: > 0 } time) verifyRate = snapshotSize / time.TotalSeconds;
                stats.EstimateByTime(null);
            }

            if (verifyFailed && request.Retention is { IsEmpty: false })
            {
                // The older snapshots may be the only good ones.
                log.Warning("Retention was skipped, because the new snapshot failed verification: no older snapshots were removed");
            }
            else if (request.Retention is { IsEmpty: false } retention)
            {
                Phase("Applying retention");
                if (!request.VerifyAfterBackup) await Task.Delay(TimeSpan.FromSeconds(2), ct);   // the server needs a moment to release the locks
                await PruneAsync(request, retention, log, stats, ct);
            }

            var outcome = stats.Warnings > 0 ? RunOutcome.Warning : RunOutcome.Success;
            return new BackupResult(outcome, started, DateTimeOffset.Now, snapshotTime, stats.Snapshot("Completed"), null,
                VerifyRate: verifyRate, Storage: await StorageSpace.QueryAsync(request.Endpoint, log, ct) ?? storage.Space);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log.Warning("Backup cancelled; the server discards the unfinished snapshot");
            return new BackupResult(RunOutcome.Cancelled, started, DateTimeOffset.Now, null, stats.Snapshot("Cancelled"), "Cancelled");
        }
        catch (Exception ex) when (ConnectionFailure.IsLocked(ex))
        {
            // Not an error yet: the caller waits for the lock to be released.
            log.Debug(ex.Message);
            return new BackupResult(RunOutcome.Failed, started, DateTimeOffset.Now, null, stats.Snapshot("Failed"),
                "The backup group is in use by another session on the server", CanRetry: true, GroupLocked: true);
        }
        catch (Exception ex) when (storage?.StoppedUpload == true || storage?.Space?.IsFull() == true || StorageSpace.IsFullError(ex))
        {
            var space = await StorageSpace.QueryAsync(request.Endpoint, log, CancellationToken.None) ?? storage?.Space;
            string error = $"The storage of datastore '{request.Endpoint.Datastore}' on the backup server is full" +
                           $"{(space is null ? "" : $" ({space.Describe()})")}. Make room on the server, then run the job again";
            log.Error($"Backup failed: {error}");
            log.Info("This run saved no snapshot; earlier snapshots are not affected. To make room, remove old snapshots on the server " +
                     "(Prune) and then run Garbage Collection. It only frees data that has not been used for 24 hours, " +
                     "so the space of removed snapshots, and of this run, can take a day to come back");
            log.Debug(ex.ToString());
            return new BackupResult(RunOutcome.Failed, started, DateTimeOffset.Now, null, stats.Snapshot("Failed"), error, Storage: space);
        }
        catch (Exception ex)
        {
            log.Error($"Backup failed: {ex.Message}");
            log.Debug(ex.ToString());
            return new BackupResult(RunOutcome.Failed, started, DateTimeOffset.Now, null, stats.Snapshot("Failed"), ex.Message,
                ConnectionFailure.IsTemporary(ex));
        }
        finally
        {
            vss?.Dispose();
            if (previous is not null) await previous.DisposeAsync();
            if (storage is not null) await storage.DisposeAsync();
        }
    }

    /// <summary>
    /// Why the previous snapshot's chunks cannot go into this one; null when they can. Referencing them would put
    /// unencrypted data in an encrypted snapshot, or data this key cannot read. Same checks as the official client.
    /// </summary>
    internal static string? WhyNotReusable(BackupManifest previous, CryptKey? key)
    {
        var indexes = previous.Files.Where(f => f.Filename.EndsWith(".didx", StringComparison.Ordinal)).ToList();
        if (key is null) return indexes.Any(f => f.IsEncrypted()) ? "it is encrypted and this one is not" : null;
        if (indexes.Any(f => !f.IsEncrypted())) return "it is not encrypted";
        if (previous.KeyFingerprint() != key.Fingerprint) return "it is encrypted with another key";
        try { previous.VerifySignature(key); return null; }
        catch (InvalidDataException) { return "its signature is not valid"; }
    }

    /// <summary>
    /// Runs the server's verification of the new snapshot (every chunk is read back and checked) and
    /// waits for it. The result also shows in the PBS web interface. Returns the time it took when it passed, and
    /// whether it found the snapshot damaged (not when the verification itself could not be run).
    /// </summary>
    private static async Task<(bool Failed, TimeSpan? Took)> VerifyAsync(BackupRequest request, long backupTime, IJobLog log, BackupStats stats, CancellationToken ct)
    {
        try
        {
            using var api = new PbsApiClient(request.Endpoint);
            string upid = await api.StartVerifyAsync(request.Endpoint.Datastore,
                new VerifyRequest(BackupType.Host, request.BackupId, backupTime, request.Endpoint.Namespace), ct);
            log.Debug($"Verification task {upid}");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var nextNote = TimeSpan.FromMinutes(1);
            Protocol.TaskStatus status;
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                status = await api.GetTaskStatusAsync(upid, ct);
                if (!status.IsRunning) break;
                if (watch.Elapsed >= nextNote)
                {
                    log.Info($"Verification still running ({Format.Duration(watch.Elapsed)})");
                    nextNote += TimeSpan.FromMinutes(5);
                }
            }

            if (status.Exitstatus == "OK")
            {
                log.Info($"Verification passed in {Format.Duration(watch.Elapsed)}");
                return (false, watch.Elapsed);
            }
            log.Warning($"Verification failed: {status.Exitstatus ?? "unknown result"}");
            stats.AddWarning();
            try
            {
                foreach (var line in await api.GetTaskLogTailAsync(upid, 15, ct))
                    log.Warning($"  server: {line}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.Debug($"Task log unavailable: {ex.Message}"); }
            return (true, null);
        }
        // Also a request that timed out, which HttpClient reports as a cancellation: the snapshot itself is saved.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.Warning($"Verification could not be run: {ex.Message}");
            stats.AddWarning();
        }
        return (false, null);
    }

    private static async Task PruneAsync(BackupRequest request, RetentionPolicy r, IJobLog log, BackupStats stats, CancellationToken ct)
    {
        try
        {
            using var api = new PbsApiClient(request.Endpoint);
            var result = await api.PruneAsync(request.Endpoint.Datastore, new PruneRequest(
                BackupType.Host, request.BackupId, request.Endpoint.Namespace, false,
                r.KeepLast, r.KeepHourly, r.KeepDaily, r.KeepWeekly, r.KeepMonthly, r.KeepYearly), ct);
            int removed = result.Count(x => !x.Keep);
            log.Info($"Retention: kept {result.Count - removed}, removed {removed} snapshot(s)");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)   // also a request that timed out
        {
            log.Warning($"Retention could not be applied: {ex.Message}");
            stats.AddWarning();
        }
    }
}

/// <summary>
/// The previous snapshot of the group, opened for change detection: its metadata archive (read on
/// demand, folder by folder) and its payload index (whose chunks may be referenced again).
/// </summary>
internal sealed class PreviousArchive : IAsyncDisposable
{
    private readonly BackupReaderSession _session;

    private PreviousArchive(BackupReaderSession session, PxarReader metadata, DynamicIndex payload, PxarEntry root)
    {
        _session = session;
        Metadata = metadata;
        Payload = payload;
        Root = root;
    }

    public PxarReader Metadata { get; }
    public DynamicIndex Payload { get; }
    public PxarEntry Root { get; }

    /// <summary>Opens the previous snapshot, or returns null (with a log line) when it cannot be used.</summary>
    public static async Task<PreviousArchive?> OpenAsync(PbsEndpoint ep, BackupWriterSession writer, string backupId,
        BackupManifest manifest, CryptKey? key, DynamicIndex payloadIndex, IJobLog log, CancellationToken ct)
    {
        BackupReaderSession? session = null;
        try
        {
            if (await writer.PreviousBackupTimeAsync(ct) is not { } time) return null;
            session = await BackupReaderSession.OpenAsync(ep, BackupType.Host, backupId, time, ct);
            // The server only hands out chunks of an index that was downloaded in this same (reader) session;
            // the copy the writer session downloaded does not count.
            var metadataIndex = await session.DownloadDynamicIndexAsync(manifest, BackupEngine.MetadataArchiveName, ct);
            var reader = new PxarReader(new RemoteArchive(session, metadataIndex, key, cacheChunks: 64, readAhead: 4));
            var root = await reader.GetRootAsync(ct);
            log.Info($"Comparing with the previous snapshot of {DateTimeOffset.FromUnixTimeSeconds(time).LocalDateTime:g}: " +
                     "unchanged files are not read again");
            return new PreviousArchive(session, reader, payloadIndex, root);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.Warning($"The previous snapshot cannot be used to skip unchanged files: {ex.Message}");
            if (session is not null) await session.DisposeAsync();
            return null;
        }
    }

    /// <summary>Children of a folder of the previous snapshot by name; null if it cannot be read.</summary>
    public Dictionary<string, PxarEntry>? List(PxarEntry dir, CancellationToken ct)
    {
        var entries = Metadata.ListAsync(dir, ct).GetAwaiter().GetResult();
        var map = new Dictionary<string, PxarEntry>(entries.Count, StringComparer.Ordinal);
        foreach (var e in entries) map.TryAdd(e.Name, e);
        return map;
    }

    public ValueTask DisposeAsync() => _session.DisposeAsync();
}

/// <summary>
/// Depth-first walk producing the split pxar archive. With a previous snapshot, files whose metadata
/// and size are unchanged are not read: like proxmox-backup-client's metadata mode, consecutive
/// unchanged files are collected into a run of the previous payload's chunks, and the run is
/// injected as a whole (references only) when it wastes little space on data of other files;
/// otherwise its files are read and encoded as usual.
/// </summary>
internal sealed class ArchiveWalker
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes CloudPlaceholder = FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    /// <summary>A run is reused only if at most this share of its chunk bytes belongs to other data (pbs-client: CHUNK_PADDING_THRESHOLD).</summary>
    internal const double PaddingThreshold = 0.1;
    /// <summary>Bounds the metadata held back while a run is collected.</summary>
    private const int MaxPendingOps = 100_000;

    private readonly ChunkStream _metadataStream;
    private readonly ChunkStream _payloadStream;
    private readonly PreviousArchive? _previous;
    private readonly ExcludeFilter _filter;
    private readonly Func<string, string> _map;
    private readonly BackupStats _stats;
    private readonly IJobLog _log;
    private readonly CancellationToken _ct;
    private readonly byte[] _buffer = GC.AllocateUninitializedArray<byte>(1024 * 1024, pinned: true);
    private PxarEncoder _pxar = null!;

    // Children of the matching folder in the previous snapshot, one level per open folder (null: no match).
    private readonly Stack<Dictionary<string, PxarEntry>?> _previousDirs = new();

    // The run being collected: previous payload chunks [_runFirst, _runLast] and the operations held back.
    private List<PendingOp> _pending = [];
    private int _runFirst = -1, _runLast = -1;
    private long _runEnd;      // end of the last file's PAYLOAD record in the previous payload stream

    public ArchiveWalker(ChunkStream metadataStream, ChunkStream payloadStream, PreviousArchive? previous,
        ExcludeFilter filter, Func<string, string> map, BackupStats stats, IJobLog log, CancellationToken ct)
    {
        _metadataStream = metadataStream;
        _payloadStream = payloadStream;
        _previous = previous;
        _filter = filter;
        _map = map;
        _stats = stats;
        _log = log;
        _ct = ct;
    }

    public void Run(SourceTree tree)
    {
        // A fixed time for the synthetic root keeps the archive start identical between runs (better deduplication).
        _pxar = new PxarEncoder(_metadataStream.Write, PxarStat.FromWindows(true, FileAttributes.Directory, DateTime.UnixEpoch),
            _payloadStream.Write);
        _previousDirs.Push(_previous is null ? null : ListPrevious(_previous.Root));

        foreach (var drive in tree.Root.Children.Values)
            WriteNode(drive);

        FlushRun();
        _pxar.Finish();
    }

    private void WriteNode(SourceNode node)
    {
        _ct.ThrowIfCancellationRequested();
        string original = node.OriginalPath;
        string source = _map(original);

        // Not Directory.Exists/DirectoryInfo: they cannot see the root of a shadow copy (see NativeDirectory).
        NativeEntry? info;
        try
        {
            info = NativeDirectory.Stat(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A drive, a folder above a source or a source itself: without it the snapshot would miss
            // everything below. Fail the run (nothing is committed) instead of storing an empty snapshot.
            throw new IOException($"Cannot read {original}{(source != original ? " in the shadow copy" : "")}: {ex.Message}", ex);
        }
        if (info is not { } found)
        {
            if (!Path.Exists(original))
            {
                if (node.Included) return;   // a missing source was already reported
                _log.Warning($"Not found: {original}");
                _stats.AddWarning();
                return;
            }
            throw new IOException($"{original} exists but cannot be found{(source != original ? " in the shadow copy" : "")} ({source}).");
        }

        var entry = new Entry(node.Name, found.IsDirectory, found.Attributes, found.Length, found.LastWriteUtc, 0);
        if (node.Included)
        {
            if (entry.IsDirectory) WriteDirectory(entry, original, source);
            else WriteFile(entry, original, source);
            return;
        }

        // A folder on the way to selected paths: only the selected children go in.
        BeginDirectory(entry);
        foreach (var child in node.Children.Values) WriteNode(child);
        EndDirectory();
    }

    private void WriteDirectory(Entry dir, string original, string source)
    {
        _ct.ThrowIfCancellationRequested();
        List<Entry> entries;
        try
        {
            entries = List(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning($"Skipped folder {original}: {ex.Message}");
            _stats.AddWarning();
            _stats.AddSkipped();
            return;
        }

        BeginDirectory(FromHandle(dir, source));
        foreach (var e in entries)
        {
            string childOriginal = Path.Join(original, e.Name);
            string childSource = Path.Join(source, e.Name);

            if (_filter.IsExcluded(childOriginal, e.Name))
            {
                _stats.AddSkipped();
                continue;
            }
            if (IsLink(e.ReparseTag))
            {
                _log.Debug($"Skipped link {childOriginal}");
                _stats.AddLink();
                continue;
            }
            if (e.ReparseTag == NativeDirectory.ReparseTagUnixSocket)
            {
                // Programs talk to each other through it. It has no contents, and Windows refuses to open it.
                _log.Debug($"Skipped socket {childOriginal}");
                _stats.AddSkipped();
                continue;
            }
            if (e.IsDirectory)
            {
                WriteDirectory(e, childOriginal, childSource);
            }
            else if ((e.Attributes & CloudPlaceholder) != 0)
            {
                _log.Info($"Skipped online-only file {childOriginal}");
                _stats.AddSkipped();
            }
            else
            {
                WriteFile(e, childOriginal, childSource);
            }
        }
        EndDirectory();
    }

    private void BeginDirectory(Entry dir)
    {
        var parent = _previousDirs.Peek();
        _previousDirs.Push(parent is not null && parent.TryGetValue(dir.Name, out var prev) && prev.IsDirectory
            ? ListPrevious(prev)
            : null);

        var stat = PxarStat.FromWindows(true, dir.Attributes, dir.LastWriteUtc);
        if (_pending.Count > 0) _pending.Add(PendingOp.Begin(dir.Name, stat));
        else _pxar.BeginDirectory(dir.Name, stat);
        _stats.AddDirectory();
    }

    private void EndDirectory()
    {
        _previousDirs.Pop();
        if (_pending.Count > 0) _pending.Add(PendingOp.End);
        else _pxar.EndDirectory();
    }

    private Dictionary<string, PxarEntry>? ListPrevious(PxarEntry dir)
    {
        try
        {
            return _previous!.List(dir, _ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Debug($"Previous snapshot: cannot list {dir.Path}: {ex.Message}");
            return null;
        }
    }

    private void WriteFile(Entry file, string original, string source)
    {
        _ct.ThrowIfCancellationRequested();
        _stats.CurrentPath = original;

        // Compared without opening the file for reading: that would have antivirus software scan every unchanged file.
        if (_previousDirs.Peek()?.ContainsKey(file.Name) == true)
        {
            var current = FromHandle(file, source);
            var currentStat = PxarStat.FromWindows(false, current.Attributes, current.LastWriteUtc);
            if (UnchangedInPrevious(file.Name, currentStat, (ulong)current.Length) is { } previous)
            {
                AddToRun(new PendingOp(PendingKind.File, file.Name, currentStat, (ulong)current.Length, previous.PayloadRecordOffset, original, source));
                return;
            }
        }

        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try
        {
            handle = Win32.OpenForBackup(source);
        }
        catch (IOException ex)
        {
            _log.Warning($"Skipped {original}: {ex.Message}");
            _stats.AddWarning();
            _stats.AddSkipped();
            return;
        }

        using (handle)
        {
            file = FromHandle(file, handle);
            var stat = PxarStat.FromWindows(false, file.Attributes, file.LastWriteUtc);

            FlushRun();
            EncodeFile(handle, file.Name, stat, (ulong)file.Length, original);
        }
    }

    /// <summary>
    /// The previous snapshot's entry for this file when it can be reused: same metadata (mode, flags,
    /// modification time) and size, stored in the payload archive. pbs-client compares the same way.
    /// </summary>
    private PxarEntry? UnchangedInPrevious(string name, PxarStat stat, ulong size)
    {
        if (_previousDirs.Peek() is not { } dir || !dir.TryGetValue(name, out var prev)) return null;
        if (prev is not { Kind: PxarKind.File, InPayloadArchive: true } || prev.Stat != stat || (ulong)prev.Size != size) return null;
        long end = prev.PayloadRecordOffset + PxarFormat.HeaderSize + prev.Size;
        return prev.PayloadRecordOffset >= 0 && end <= _previous!.Payload.Size ? prev : null;
    }

    private void AddToRun(PendingOp file)
    {
        var index = _previous!.Payload;
        long start = file.PreviousOffset;
        long end = start + PxarFormat.HeaderSize + (long)file.Size;
        int first = index.FindChunk(start), last = index.FindChunk(end - 1);

        // A run is one contiguous range of previous chunks with payload offsets in order.
        if (_runFirst >= 0 && (start < _runEnd || first > _runLast + 1)) FlushRun();
        if (_runFirst < 0) _runFirst = first;
        _runLast = Math.Max(_runLast, last);
        _runEnd = end;
        _pending.Add(file);
        _stats.AddPending((long)file.Size);
        if (_pending.Count >= MaxPendingOps) FlushRun();
    }

    /// <summary>
    /// Writes the held-back operations. The longest leading part of the run whose chunks hold at most
    /// <see cref="PaddingThreshold"/> of other data is injected as references; files after it (usually
    /// those sharing the last chunk with changed data) are read and encoded again.
    /// </summary>
    private void FlushRun()
    {
        if (_pending.Count == 0) return;
        var ops = _pending;
        _pending = [];
        _stats.ClearPending();   // counted below as unchanged or read
        var index = _previous!.Payload;
        long runStart = index.ChunkStart(_runFirst);

        // Choose the reused prefix: the last file at which the chunks up to it are still mostly its run's data.
        int reuseUpTo = -1, lastChunk = -1, files = 0;
        long useful = 0;
        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            if (op.Kind != PendingKind.File) continue;
            files++;
            long end = op.PreviousOffset + PxarFormat.HeaderSize + (long)op.Size;
            useful += end - op.PreviousOffset;
            int chunk = index.FindChunk(end - 1);
            long bytes = index.ChunkEnd(chunk) - runStart;
            if (bytes - useful <= bytes * PaddingThreshold)
            {
                reuseUpTo = i;
                lastChunk = chunk;
            }
        }

        ulong injectedAt = _pxar.PayloadPosition;
        if (reuseUpTo >= 0)
        {
            if (_payloadStream.Size != injectedAt)
                throw new InvalidOperationException("Payload stream and encoder are out of step.");
            _payloadStream.InjectChunks(index, _runFirst, lastChunk);
            _pxar.AdvancePayload((ulong)(index.ChunkEnd(lastChunk) - runStart));
        }
        int reread = ops.Skip(reuseUpTo + 1).Count(o => o.Kind == PendingKind.File);
        if (reread > 0)
            _log.Debug($"Reading {reread} of {files} unchanged file(s) again: reusing their chunks would store mostly other data");

        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            switch (op.Kind)
            {
                case PendingKind.Begin:
                    _pxar.BeginDirectory(op.Name, op.Stat);
                    break;
                case PendingKind.End:
                    _pxar.EndDirectory();
                    break;
                case PendingKind.File when i <= reuseUpTo:
                    _pxar.AddPayloadRef(op.Name, op.Stat, op.Size, injectedAt + (ulong)(op.PreviousOffset - runStart));
                    _stats.AddFile();
                    _stats.AddUnchanged((long)op.Size);
                    break;
                default:
                    ReencodeFile(op);
                    break;
            }
        }

        _runFirst = _runLast = -1;
        _runEnd = 0;
    }

    private void ReencodeFile(PendingOp op)
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try
        {
            handle = Win32.OpenForBackup(op.Source);
        }
        catch (IOException ex)
        {
            _log.Warning($"Skipped {op.Original}: {ex.Message}");
            _stats.AddWarning();
            _stats.AddSkipped();
            return;
        }
        using (handle)
        {
            // Same metadata as decided on (a shadow copy does not change); the size is announced up front.
            EncodeFile(handle, op.Name, op.Stat, op.Size, op.Original);
        }
    }

    private void EncodeFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string name, PxarStat stat, ulong size, string original)
    {
        _stats.CurrentPath = original;
        _pxar.BeginFile(name, stat, size);

        long offset = 0;
        string? problem = null;
        while ((ulong)offset < size)
        {
            _ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min(_buffer.Length, (long)size - offset);
            int n;
            try
            {
                n = RandomAccess.Read(handle, _buffer.AsSpan(0, want), offset);
            }
            catch (IOException ex)
            {
                problem = $"read error at {offset:N0}: {ex.Message}";
                break;
            }
            if (n == 0)
            {
                problem = "file became shorter while it was read";
                break;
            }
            _pxar.WritePayload(_buffer.AsSpan(0, n));
            _stats.AddRead(n);
            offset += n;
        }

        if (problem is not null)
        {
            // The archive must contain exactly the announced size: fill the rest with zeros.
            Array.Clear(_buffer);
            while (_pxar.PayloadRemaining > 0)
                _pxar.WritePayload(_buffer.AsSpan(0, (int)Math.Min((ulong)_buffer.Length, _pxar.PayloadRemaining)));
            _log.Warning($"{original}: {problem}; stored copy is incomplete");
            _stats.AddWarning();
        }

        _pxar.EndFile(incomplete: problem is not null);   // the next run must read it again
        _stats.AddFile();
    }

    /// <summary>
    /// Metadata from the item itself. Directory listings return the copy cached in the parent folder's
    /// index, which NTFS updates lazily (folder times, sizes of files being written), so it can be stale.
    /// </summary>
    private static Entry FromHandle(Entry e, Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        try
        {
            return e with
            {
                Attributes = File.GetAttributes(handle),
                LastWriteUtc = File.GetLastWriteTimeUtc(handle),
                Length = e.IsDirectory ? 0 : RandomAccess.GetLength(handle),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return e; }
    }

    private static Entry FromHandle(Entry e, string path)
    {
        try
        {
            using var handle = Win32.OpenForAttributes(path);
            return FromHandle(e, handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return e; }
    }

    // Not FileSystemEnumerable: it lists nothing at the root of a shadow copy (see NativeDirectory).
    private static List<Entry> List(string directory) =>
        NativeDirectory.List(directory).ConvertAll(static e => new Entry(e.Name, e.IsDirectory, e.Attributes, e.Length, e.LastWriteUtc, e.ReparseTag));

    /// <summary>
    /// Symbolic links, junctions and mounted folders (name-surrogate reparse points) point elsewhere and
    /// are not followed; app execution aliases cannot be read. Other reparse points (deduplicated or
    /// cloud files, for example) are regular data.
    /// </summary>
    private static bool IsLink(uint reparseTag) =>
        reparseTag != 0 && ((reparseTag & 0x20000000) != 0 || reparseTag == NativeDirectory.ReparseTagAppExecLink);

    private readonly record struct Entry(string Name, bool IsDirectory, FileAttributes Attributes, long Length, DateTime LastWriteUtc, uint ReparseTag);

    private enum PendingKind { Begin, End, File }

    /// <summary>A walk step held back while a run of unchanged files is collected.</summary>
    private sealed record PendingOp(PendingKind Kind, string Name, PxarStat Stat, ulong Size, long PreviousOffset, string Original, string Source)
    {
        public static PendingOp Begin(string name, PxarStat stat) => new(PendingKind.Begin, name, stat, 0, 0, "", "");
        public static readonly PendingOp End = new(PendingKind.End, "", default, 0, 0, "", "");
    }
}
