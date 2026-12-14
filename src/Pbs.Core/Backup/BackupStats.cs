namespace Pbs.Core.Backup;

/// <summary>Live counters, updated from several threads.</summary>
public sealed class BackupStats
{
    private long _bytesRead, _bytesNew, _bytesReused, _bytesUploaded;
    private long _chunksNew, _chunksReused;
    private long _files, _directories, _skipped, _warnings, _links;
    private long _filesUnchanged, _bytesUnchanged;
    private long _filesPending, _bytesPending;

    public long BytesRead => Volatile.Read(ref _bytesRead);
    public long BytesNew => Volatile.Read(ref _bytesNew);
    public long BytesReused => Volatile.Read(ref _bytesReused);
    public long BytesUploaded => Volatile.Read(ref _bytesUploaded);
    public long ChunksNew => Volatile.Read(ref _chunksNew);
    public long ChunksReused => Volatile.Read(ref _chunksReused);
    public long Files => Volatile.Read(ref _files);
    public long Directories => Volatile.Read(ref _directories);
    public long Skipped => Volatile.Read(ref _skipped);
    public long Warnings => Volatile.Read(ref _warnings);
    public long Links => Volatile.Read(ref _links);
    /// <summary>Files found unchanged since the previous snapshot and not read again.</summary>
    public long FilesUnchanged => Volatile.Read(ref _filesUnchanged);
    public long BytesUnchanged => Volatile.Read(ref _bytesUnchanged);

    /// <summary>Size of the same archive in the previous snapshot; used to estimate progress.</summary>
    public long EstimatedTotal { get; set; }
    public volatile string? CurrentPath;

    private long _estimateStart, _estimateMilliseconds;

    /// <summary>
    /// Progress by time, for work on the server that reports none (verification): reaches 100% after
    /// <paramref name="expected"/>. Null ends it.
    /// </summary>
    internal void EstimateByTime(TimeSpan? expected)
    {
        Volatile.Write(ref _estimateStart, Environment.TickCount64);
        Volatile.Write(ref _estimateMilliseconds, (long)(expected?.TotalMilliseconds ?? 0));
    }

    private double? TimeFraction =>
        Volatile.Read(ref _estimateMilliseconds) is > 0 and var total
            ? (double)(Environment.TickCount64 - Volatile.Read(ref _estimateStart)) / total
            : null;

    internal void AddRead(long n) => Interlocked.Add(ref _bytesRead, n);
    internal void AddNew(long raw, long encoded)
    {
        Interlocked.Increment(ref _chunksNew);
        Interlocked.Add(ref _bytesNew, raw);
        Interlocked.Add(ref _bytesUploaded, encoded);
    }
    internal void AddReused(long raw)
    {
        Interlocked.Increment(ref _chunksReused);
        Interlocked.Add(ref _bytesReused, raw);
    }
    internal void AddFile() => Interlocked.Increment(ref _files);
    internal void AddUnchanged(long size)
    {
        Interlocked.Increment(ref _filesUnchanged);
        Interlocked.Add(ref _bytesUnchanged, size);
    }

    /// <summary>
    /// Unchanged files held back until it is known whether their chunks can be reused; only live
    /// progress counts them, so it keeps moving during a long run of unchanged files.
    /// </summary>
    internal void AddPending(long size)
    {
        Interlocked.Increment(ref _filesPending);
        Interlocked.Add(ref _bytesPending, size);
    }
    internal void ClearPending()
    {
        Volatile.Write(ref _filesPending, 0);
        Volatile.Write(ref _bytesPending, 0);
    }
    internal void AddDirectory() => Interlocked.Increment(ref _directories);
    internal void AddSkipped() => Interlocked.Increment(ref _skipped);
    internal void AddLink() { Interlocked.Increment(ref _links); AddSkipped(); }
    internal void AddWarning() => Interlocked.Increment(ref _warnings);

    public BackupProgress Snapshot(string phase) => new(
        phase, BytesRead, EstimatedTotal, BytesNew, BytesReused, BytesUploaded,
        ChunksNew, ChunksReused, Files + Volatile.Read(ref _filesPending), Directories, Skipped, Warnings, CurrentPath,
        FilesUnchanged + Volatile.Read(ref _filesPending), BytesUnchanged + Volatile.Read(ref _bytesPending), TimeFraction);
}

/// <summary>Immutable progress report.</summary>
public sealed record BackupProgress(
    string Phase,
    long BytesRead,
    long EstimatedTotal,
    long BytesNew,
    long BytesReused,
    long BytesUploaded,
    long ChunksNew,
    long ChunksReused,
    long Files,
    long Directories,
    long Skipped,
    long Warnings,
    string? CurrentPath,
    long FilesUnchanged = 0,
    long BytesUnchanged = 0,
    double? TimeFraction = null)
{
    /// <summary>0..1, or null when there is no estimate (first backup).</summary>
    public double? Fraction => TimeFraction is { } t ? Math.Clamp(t, 0, 0.99) : EstimatedTotal > 0 ? Math.Clamp((double)(BytesRead + BytesUnchanged) / EstimatedTotal, 0, 0.99) : null;
}
