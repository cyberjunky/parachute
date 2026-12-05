using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.Vss;

namespace Pbs.Core.Native;

/// <summary>
/// Volume Shadow Copy snapshot set for a backup run. Writers (SQL Server, Exchange, registry, ...)
/// are involved, so application data is consistent. Uses VSS_BT_COPY so other backup software's
/// history (e.g. log truncation) is not affected. The snapshots are non-persistent and vanish
/// when the set is disposed. Requires administrator rights; the process must be 64-bit on 64-bit Windows.
/// </summary>
public sealed unsafe class ShadowCopySet : IDisposable
{
    private const int VSS_S_ASYNC_FINISHED = 0x0004230A;
    private const int VSS_S_ASYNC_CANCELLED = 0x0004230B;

    private IVssBackupComponents? _components;
    private readonly Dictionary<string, string> _deviceByVolume = new(StringComparer.OrdinalIgnoreCase);
    private bool _completed;

    private ShadowCopySet() { }

    /// <summary>Volume root → shadow copy device (\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN).</summary>
    public IReadOnlyDictionary<string, string> Devices => _deviceByVolume;

    /// <summary>Creates one shadow copy per volume (e.g. "C:\").</summary>
    public static ShadowCopySet Create(IEnumerable<string> volumes, Action<string>? log = null, CancellationToken ct = default)
    {
        var set = new ShadowCopySet();
        try
        {
            Marshal.ThrowExceptionForHR(PInvoke.CreateVssBackupComponentsInternal(out var vss));
            set._components = vss;

            vss.InitializeForBackup(default);
            vss.SetContext((int)VSS_SNAPSHOT_CONTEXT.VSS_CTX_BACKUP);
            vss.SetBackupState(0, 0, VSS_BACKUP_TYPE.VSS_BT_COPY, 0);

            log?.Invoke("Gathering VSS writer metadata");
            vss.GatherWriterMetadata(out var gather);
            Wait(gather, "gather writer metadata", ct);
            vss.FreeWriterMetadata();

            Guid setId;
            vss.StartSnapshotSet(&setId);

            var snapshotIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in volumes.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string volume = NormalizeVolume(raw);
                fixed (char* p = volume)
                {
                    vss.AddToSnapshotSet(in *(ushort*)p, Guid.Empty, out Guid snapId);
                    snapshotIds[volume] = snapId;
                }
            }

            log?.Invoke("Preparing writers for backup");
            vss.PrepareForBackup(out var prepare);
            Wait(prepare, "prepare for backup", ct);

            log?.Invoke($"Creating shadow copies of {string.Join(", ", snapshotIds.Keys)}");
            vss.DoSnapshotSet(out var doSet);
            Wait(doSet, "create snapshot set", ct);

            foreach (var (volume, id) in snapshotIds)
            {
                VSS_SNAPSHOT_PROP prop;
                vss.GetSnapshotProperties(id, &prop);
                try
                {
                    set._deviceByVolume[volume] = new string((char*)prop.m_pwszSnapshotDeviceObject);
                }
                finally
                {
                    PInvoke.VssFreeSnapshotPropertiesInternal(&prop);
                }
            }
            return set;
        }
        catch
        {
            set.Abort();
            throw;
        }
    }

    /// <summary>Maps C:\path to the same path inside the shadow copy.</summary>
    public string MapPath(string originalPath)
    {
        string volume = NormalizeVolume(Path.GetPathRoot(originalPath) ?? originalPath);
        if (!_deviceByVolume.TryGetValue(volume, out var device)) return originalPath;
        string rest = originalPath[Math.Min(volume.Length, originalPath.Length)..];
        return device + @"\" + rest;
    }

    private static string NormalizeVolume(string v)
    {
        v = v.Trim();
        if (v.Length == 2 && v[1] == ':') v += @"\";
        if (!v.EndsWith('\\')) v += @"\";
        return char.ToUpperInvariant(v[0]) + v[1..];
    }

    private static void Wait(IVssAsync async, string what, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                // Poll so cancellation is honoured while writers work.
                async.Wait(1000);
                HRESULT hr;
                int reserved = 0;
                async.QueryStatus(&hr, ref reserved);
                if (hr.Value == VSS_S_ASYNC_FINISHED) return;
                if (hr.Value == VSS_S_ASYNC_CANCELLED) throw new OperationCanceledException($"VSS {what} was cancelled.");
                if (hr.Failed) throw new COMException($"VSS failed to {what} (0x{hr.Value:X8}).", hr.Value);
                if (ct.IsCancellationRequested)
                {
                    try { async.Cancel(); } catch (COMException) { }
                    ct.ThrowIfCancellationRequested();
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(async);
        }
    }

    /// <summary>Tells writers the backup succeeded (call before Dispose on success).</summary>
    public void Complete()
    {
        if (_components is null || _completed) return;
        _completed = true;
        try
        {
            _components.BackupComplete(out var done);
            Wait(done, "complete backup", CancellationToken.None);
        }
        catch (COMException) { /* snapshots are released regardless */ }
    }

    private void Abort()
    {
        if (_components is null) return;
        try { _components.AbortBackup(); } catch (COMException) { }
    }

    public void Dispose()
    {
        var c = Interlocked.Exchange(ref _components, null);
        if (c is null) return;
        if (!_completed)
        {
            try { c.AbortBackup(); } catch (COMException) { }
        }
        Marshal.FinalReleaseComObject(c);   // releasing the last reference deletes non-persistent snapshots
    }
}
