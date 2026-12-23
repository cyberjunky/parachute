using Pbs.Core.Backup;
using Pbs.Core.Formats;
using Pbs.Core.Logging;
using Pbs.Core.Native;
using Pbs.Core.Protocol;
using Pbs.Core.Pxar;

namespace Pbs.Core.Restore;

/// <summary>Identifies one snapshot: host/&lt;id&gt;/&lt;time&gt; in a datastore (and namespace).</summary>
public sealed record SnapshotRef(string BackupType, string BackupId, long BackupTime)
{
    public DateTimeOffset Time => DateTimeOffset.FromUnixTimeSeconds(BackupTime);
    public override string ToString() => $"{BackupType}/{BackupId}/{Time.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}";
}

/// <summary>
/// An open snapshot: one reader session plus the pxar archives in it. Keep it open while the
/// user browses; every listing reuses the session and the chunk cache.
/// </summary>
public sealed class SnapshotBrowser : IAsyncDisposable
{
    private readonly BackupReaderSession _session;
    private readonly BackupManifest _manifest;
    private readonly CryptKey? _key;
    private readonly Dictionary<string, PxarReader> _readers = new(StringComparer.Ordinal);

    private SnapshotBrowser(BackupReaderSession session, BackupManifest manifest, CryptKey? key, SnapshotRef snapshot, List<string> archives)
    {
        _session = session;
        _manifest = manifest;
        _key = key;
        Snapshot = snapshot;
        Archives = archives;
    }

    public SnapshotRef Snapshot { get; }

    /// <summary>
    /// pxar archives in the snapshot: files.mpxar.didx (split; its payload archive is opened with it),
    /// files.pxar.didx from earlier versions, or e.g. root.pxar.didx from the Linux client.
    /// </summary>
    public IReadOnlyList<string> Archives { get; }

    /// <summary>
    /// Opens a snapshot. <paramref name="findKey"/> gives the encryption key with a fingerprint, or null when there is
    /// none; it is only asked when the snapshot was made with a key.
    /// </summary>
    public static async Task<SnapshotBrowser> OpenAsync(PbsEndpoint ep, SnapshotRef snapshot, Func<string, CryptKey?> findKey, CancellationToken ct = default)
    {
        var session = await BackupReaderSession.OpenAsync(ep, snapshot.BackupType, snapshot.BackupId, snapshot.BackupTime, ct);
        try
        {
            var manifest = await session.DownloadManifestAsync(ct);
            string? fingerprint = manifest.KeyFingerprint();
            var key = fingerprint is null ? null : findKey(fingerprint);
            if (key is not null) manifest.VerifySignature(key);
            else if (manifest.Files.Any(f => f.IsEncrypted()))
                throw new InvalidOperationException("This snapshot is encrypted and its key is not on this computer. Import the key file in Settings → Encryption. "
                    + (fingerprint is null ? "The snapshot does not say which key it needs." : $"It needs the key {CryptKey.ShortFingerprint(fingerprint)}."));
            var names = manifest.Files.Select(f => f.Filename).ToHashSet(StringComparer.Ordinal);
            var archives = names
                .Where(n => n.EndsWith(".pxar.didx", StringComparison.Ordinal)
                            || n.EndsWith(".mpxar.didx", StringComparison.Ordinal) && names.Contains(PayloadName(n)))
                .OrderBy(n => n is BackupEngine.MetadataArchiveName or BackupEngine.ArchiveName ? 0 : 1)
                .ThenBy(n => n, StringComparer.Ordinal)
                .ToList();
            if (archives.Count == 0)
                throw new NotSupportedException("This snapshot contains no file archive (it may be a VM or container image).");
            return new SnapshotBrowser(session, manifest, key, snapshot, archives);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public async Task<PxarReader> GetReaderAsync(string archive, CancellationToken ct = default)
    {
        if (_readers.TryGetValue(archive, out var r)) return r;
        var index = await _session.DownloadDynamicIndexAsync(_manifest, archive, ct);
        if (archive.EndsWith(".mpxar.didx", StringComparison.Ordinal))
        {
            var payload = await _session.DownloadDynamicIndexAsync(_manifest, PayloadName(archive), ct);
            r = new PxarReader(new RemoteArchive(_session, index, KeyFor(archive)), new RemoteArchive(_session, payload, KeyFor(PayloadName(archive))));
        }
        else
        {
            r = new PxarReader(new RemoteArchive(_session, index, KeyFor(archive)));
        }
        _readers[archive] = r;
        return r;
    }

    private CryptKey? KeyFor(string archive) =>
        _manifest.Files.First(f => f.Filename == archive).IsEncrypted() ? _key : null;

    /// <summary>files.mpxar.didx → files.ppxar.didx</summary>
    public static string PayloadName(string metadataArchive) =>
        metadataArchive[..^".mpxar.didx".Length] + ".ppxar.didx";

    public ValueTask DisposeAsync() => _session.DisposeAsync();
}

public enum OverwriteMode { Overwrite, SkipExisting }

public sealed record RestoreItem(string Archive, PxarEntry Entry);

public sealed record RestoreProgress(long BytesDone, long BytesTotal, long FilesDone, long FilesTotal, long Errors, string? Current);

public sealed record RestoreResult(RunOutcome Outcome, long Files, long Bytes, long Errors, string? Error);

public static class RestoreEngine
{
    /// <summary>
    /// Restores entries. With <paramref name="targetFolder"/> null, items go back to their original
    /// location (archive path /C/Users/... → C:\Users\...). Otherwise each item is placed inside the target folder.
    /// </summary>
    public static Task<RestoreResult> RunAsync(
        SnapshotBrowser browser,
        IReadOnlyList<RestoreItem> items,
        string? targetFolder,
        OverwriteMode overwrite,
        IJobLog log,
        Action<RestoreProgress>? onProgress,
        CancellationToken ct) => RunAsync(browser.GetReaderAsync, items, targetFolder, overwrite, log, onProgress, ct);

    /// <summary>The restore itself, with the archives from any source (tests use one in memory).</summary>
    internal static async Task<RestoreResult> RunAsync(
        Func<string, CancellationToken, Task<PxarReader>> getReader,
        IReadOnlyList<RestoreItem> items,
        string? targetFolder,
        OverwriteMode overwrite,
        IJobLog log,
        Action<RestoreProgress>? onProgress,
        CancellationToken ct)
    {
        long bytesDone = 0, filesDone = 0, errors = 0;
        string? current = null;
        long bytesTotal = 0, filesTotal = 0;
        using var timer = new Timer(_ => onProgress?.Invoke(new RestoreProgress(
            Interlocked.Read(ref bytesDone), bytesTotal, filesDone, filesTotal, errors, current)), null, 300, 300);

        try
        {
            // Pass 1: plan (walks directory metadata only).
            var plan = new List<(PxarReader Reader, PxarEntry Entry, string Destination)>();
            foreach (var item in items)
            {
                var reader = await getReader(item.Archive, ct);
                string dest = targetFolder is null
                    ? OriginalLocation(item.Entry.Path) ?? throw new InvalidOperationException(
                        $"'{item.Entry.Path}' has no original Windows location; choose a target folder.")
                    : Path.Combine(targetFolder, SafeName(item.Entry.Name.Length > 0 ? item.Entry.Name : "restore"));
                await PlanAsync(reader, item.Entry, dest, plan, ct);
            }
            // Links are checked below this folder: a target folder is the user's choice, the rest is not.
            string RootOf(string dest) => targetFolder ?? Path.GetPathRoot(dest)!;
            var finalRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string FinalRoot(string root)
            {
                if (!finalRoots.TryGetValue(root, out var final))
                {
                    // A new target folder does not exist yet when only files are restored into it.
                    Directory.CreateDirectory(root);
                    using var handle = Win32.OpenForAttributes(root);
                    finalRoots[root] = final = Win32.FinalPath(handle);
                }
                return final;
            }
            filesTotal = plan.Count(p => p.Entry.Kind == PxarKind.File);
            bytesTotal = plan.Where(p => p.Entry.Kind == PxarKind.File).Sum(p => p.Entry.Size);
            log.Info($"Restoring {filesTotal:N0} files, {Format.Bytes(bytesTotal)}");

            // Pass 2: create folders and files, then apply folder times (children change them).
            var folders = new List<(PxarEntry Entry, string Destination)>();
            foreach (var (reader, entry, dest) in plan)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (entry.Kind is PxarKind.Directory or PxarKind.File && FindLinkOnPath(RootOf(dest), dest) is { } link)
                        throw new IOException($"not restored, because {link} is a link (junction or symbolic link)");
                    switch (entry.Kind)
                    {
                        case PxarKind.Directory:
                            Directory.CreateDirectory(dest);
                            folders.Add((entry, dest));
                            break;
                        case PxarKind.File:
                            current = dest;
                            string root = RootOf(dest);
                            if (await RestoreFileAsync(reader, entry, dest, root, FinalRoot(root), overwrite, n => Interlocked.Add(ref bytesDone, n), ct))
                                filesDone++;
                            else
                                Interlocked.Add(ref bytesDone, entry.Size);
                            break;
                        default:
                            log.Info($"Skipped {entry.Kind.ToString().ToLowerInvariant()} {entry.Path}");
                            break;
                    }
                }
                // Damaged or missing data on the server costs this file only; a lost connection ends the restore.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or InvalidDataException or System.Security.Cryptography.CryptographicException or PbsException)
                {
                    errors++;
                    log.Warning($"{dest}: {ex.Message}");
                }
            }
            for (int i = folders.Count - 1; i >= 0; i--)
                if (FindLinkOnPath(RootOf(folders[i].Destination), folders[i].Destination) is null)
                    ApplyMetadata(folders[i].Destination, folders[i].Entry.Stat, directory: true);

            var outcome = errors > 0 ? RunOutcome.Warning : RunOutcome.Success;
            log.Info($"Restore finished: {filesDone:N0} files, {errors:N0} errors");
            onProgress?.Invoke(new RestoreProgress(bytesDone, bytesTotal, filesDone, filesTotal, errors, null));
            return new RestoreResult(outcome, filesDone, bytesDone, errors, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log.Warning("Restore cancelled");
            return new RestoreResult(RunOutcome.Cancelled, filesDone, bytesDone, errors, "Cancelled");
        }
        catch (Exception ex)
        {
            log.Error($"Restore failed: {ex.Message}");
            return new RestoreResult(RunOutcome.Failed, filesDone, bytesDone, errors, ex.Message);
        }
    }

    private static async Task PlanAsync(PxarReader reader, PxarEntry entry, string dest,
        List<(PxarReader, PxarEntry, string)> plan, CancellationToken ct)
    {
        plan.Add((reader, entry, dest));
        if (!entry.IsDirectory) return;
        foreach (var child in await reader.ListAsync(entry, ct))
            await PlanAsync(reader, child, Path.Combine(dest, SafeName(child.Name)), plan, ct);
    }

    private static async Task<bool> RestoreFileAsync(PxarReader reader, PxarEntry entry, string dest,
        string root, string finalRoot, OverwriteMode overwrite, Action<int> progress, CancellationToken ct)
    {
        if (File.Exists(dest))
        {
            if (overwrite == OverwriteMode.SkipExisting) return false;
            File.SetAttributes(dest, FileAttributes.Normal);
        }
        string folder = Path.GetDirectoryName(dest)!;
        Directory.CreateDirectory(folder);

        // A fresh random name that must not exist yet, so a planted file or link cannot be opened instead.
        string temp = Path.Combine(folder, $"~pbs-restore-{Guid.NewGuid():N}.tmp");
        bool moved = false;
        try
        {
            await using (var fs = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                PreallocationSize = Math.Max(0, entry.Size),
                Options = FileOptions.SequentialScan,
                BufferSize = 0,
            }))
            {
                // The folder may have been swapped for a junction after the check: write only where we meant to.
                string actual = Win32.FinalPath(fs.SafeFileHandle);
                string expected = Path.Join(finalRoot, Path.GetRelativePath(root, temp));
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    fs.Close();
                    File.Delete(actual);
                    throw new IOException($"not restored, because {folder} now leads to {Path.GetDirectoryName(actual)}");
                }
                await reader.CopyPayloadAsync(entry, fs, progress, ct);
            }
            if (FindLinkOnPath(root, dest) is { } link)
                throw new IOException($"not restored, because {link} is a link (junction or symbolic link)");
            File.Move(temp, dest, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved) try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        ApplyMetadata(dest, entry.Stat, directory: false);
        return true;
    }

    /// <summary>
    /// The first existing component of <paramref name="path"/> below <paramref name="root"/> (the path itself
    /// included) that is a junction, symbolic link or mount point; null when there is none. Restoring through one
    /// would let whoever made it redirect a privileged restore anywhere. Cloud placeholders (OneDrive) are not links.
    /// </summary>
    public static string? FindLinkOnPath(string root, string path)
    {
        string full = Path.GetFullPath(path);
        string current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!full.StartsWith(current + @"\", StringComparison.OrdinalIgnoreCase) && !full.Equals(current, StringComparison.OrdinalIgnoreCase))
            return full;   // outside the root: never expected, refuse
        foreach (string part in full[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileAttributes attrs;
            try { attrs = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            if ((attrs & FileAttributes.ReparsePoint) == 0) continue;
            FileSystemInfo info = (attrs & FileAttributes.Directory) != 0 ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null) return current;
        }
        return null;
    }

    private static void ApplyMetadata(string path, PxarStat stat, bool directory)
    {
        try
        {
            var mtime = stat.MTime.UtcDateTime;
            if (directory) Directory.SetLastWriteTimeUtc(path, mtime);
            else File.SetLastWriteTimeUtc(path, mtime);

            var attrs = directory ? FileAttributes.Directory : FileAttributes.Normal;
            if ((stat.Flags & PxarFormat.FlagHidden) != 0) attrs |= FileAttributes.Hidden;
            if ((stat.Flags & PxarFormat.FlagSystem) != 0) attrs |= FileAttributes.System;
            if ((stat.Flags & PxarFormat.FlagArchive) != 0) attrs |= FileAttributes.Archive;
            if (!directory && (stat.Mode & PxarFormat.ModeOwnerWrite) == 0) attrs |= FileAttributes.ReadOnly;
            if (attrs is not (FileAttributes.Directory or FileAttributes.Normal))
                File.SetAttributes(path, attrs);
        }
        // ArgumentOutOfRange: a time that Windows cannot store. The data matters more than the metadata.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }
    }

    /// <summary>/C/Users/x → C:\Users\x for archives written by this client; null otherwise.</summary>
    public static string? OriginalLocation(string archivePath)
    {
        var parts = archivePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Length != 1 || !char.IsAsciiLetter(parts[0][0])) return null;
        return parts[0].ToUpperInvariant() + @":\" + string.Join('\\', parts.Skip(1).Select(SafeName));
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Makes a name from any archive (e.g. Linux) valid on Windows.</summary>
    public static string SafeName(string name)
    {
        var chars = name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray();
        var s = new string(chars);
        if (s is "" or "." or "..") s = "_";
        if (s.EndsWith('.') || s.EndsWith(' ')) s = s[..^1] + "_";
        string stem = s.Split('.')[0];
        if (Reserved.Contains(stem)) s = "_" + s;
        return s;
    }
}
