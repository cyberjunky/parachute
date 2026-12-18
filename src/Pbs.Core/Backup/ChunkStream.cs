using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Pbs.Core.Formats;
using Pbs.Core.Protocol;

namespace Pbs.Core.Backup;

/// <summary>
/// Chunks used by one backup session. Maps digest → completion of its upload, so a digest is
/// uploaded at most once and appends wait for the upload they depend on. Chunks of the previous
/// snapshot are pre-registered as already present.
/// </summary>
internal sealed class SessionChunks
{
    private readonly ConcurrentDictionary<string, Task> _chunks = new(StringComparer.Ordinal);

    public void AddKnown(string digestHex) => _chunks.TryAdd(digestHex, Task.CompletedTask);

    public int Count => _chunks.Count;

    public bool TryGet(string digestHex, out Task upload) => _chunks.TryGetValue(digestHex, out upload!);

    public void Register(string digestHex, Task upload) => _chunks[digestHex] = upload;
}

/// <summary>
/// Turns a byte stream into a PBS dynamic index: content-defined chunking, SHA-256,
/// parallel zstd (+ encryption) + upload over the multiplexed HTTP/2 session, and in-order index appends.
/// <see cref="Write"/> is synchronous and applies back-pressure when too many uploads are in flight.
/// </summary>
internal sealed class ChunkStream : IAsyncDisposable
{
    private const int AppendBatch = 128;

    private readonly BackupWriterSession _session;
    private readonly SessionChunks _chunks;
    private readonly BackupStats _stats;
    private readonly UploadThrottle? _throttle;
    private readonly CryptKey? _key;
    private readonly CancellationToken _ct;
    private readonly Chunker _chunker = new();
    private readonly byte[] _buffer;
    private readonly SemaphoreSlim _inflight;
    private readonly DynamicIndexChecksum _csum = new();
    private readonly Channel<PendingAppend> _appends = Channel.CreateUnbounded<PendingAppend>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _appender;

    private int _fill;
    private ulong _offset;
    private ulong _count;
    private volatile Exception? _fault;
    private int _wid;

    private ChunkStream(BackupWriterSession session, SessionChunks chunks, BackupStats stats, int wid, string archiveName,
        int maxInflight, UploadThrottle? throttle, CryptKey? key, CancellationToken ct)
    {
        _session = session;
        _chunks = chunks;
        _stats = stats;
        _throttle = throttle;
        _key = key;
        _wid = wid;
        ArchiveName = archiveName;
        _ct = ct;
        _buffer = new byte[_chunker.MaxChunkSize];
        _inflight = new SemaphoreSlim(maxInflight, maxInflight);
        _appender = Task.Run(AppendLoopAsync, CancellationToken.None);
    }

    public string ArchiveName { get; }
    public ulong Size => _offset + (ulong)_fill;

    public static async Task<ChunkStream> CreateAsync(BackupWriterSession session, SessionChunks chunks, BackupStats stats,
        string archiveName, int maxInflight, UploadThrottle? throttle, CryptKey? key, CancellationToken ct)
    {
        int wid = await session.CreateDynamicIndexAsync(archiveName, ct);
        return new ChunkStream(session, chunks, stats, wid, archiveName, maxInflight, throttle, key, ct);
    }

    /// <summary>
    /// Appends whole chunks of a previous snapshot's index without their data: the stream is cut at
    /// the current position first (a forced chunk boundary), as proxmox-backup-client does when it
    /// injects reused payload chunks. The server must know the chunks (previous index downloaded).
    /// </summary>
    public void InjectChunks(DynamicIndex previous, int first, int last)
    {
        ThrowIfFaulted();
        Commit();
        _chunker.Reset();
        for (int i = first; i <= last; i++)
        {
            int size = (int)(previous.ChunkEnd(i) - previous.ChunkStart(i));
            string hex = previous.DigestHex(i);
            if (!_chunks.TryGet(hex, out Task upload))
                throw new InvalidOperationException($"Chunk {hex[..12]} of the previous snapshot is not known to this session.");
            _stats.AddReused(size);
            ulong start = _offset;
            _offset += (ulong)size;
            _count++;
            _csum.Add(_offset, previous.Digest(i));
            _appends.Writer.TryWrite(new PendingAppend(hex, start, upload));
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            ThrowIfFaulted();
            int boundary = _chunker.Scan(data);
            if (boundary == 0)
            {
                data.CopyTo(_buffer.AsSpan(_fill));
                _fill += data.Length;
                return;
            }
            data[..boundary].CopyTo(_buffer.AsSpan(_fill));
            _fill += boundary;
            data = data[boundary..];
            Commit();
        }
    }

    private void Commit()
    {
        if (_fill == 0) return;
        ReadOnlySpan<byte> chunk = _buffer.AsSpan(0, _fill);
        byte[] digest = _key?.ComputeDigest(chunk) ?? SHA256.HashData(chunk);
        string hex = Convert.ToHexStringLower(digest);
        int size = _fill;

        if (_chunks.TryGet(hex, out Task upload))
        {
            _stats.AddReused(size);
        }
        else
        {
            _inflight.Wait(_ct);
            byte[] copy = ArrayPool<byte>.Shared.Rent(size);
            chunk.CopyTo(copy);
            upload = Task.Run(() => UploadAsync(digest, copy, size), CancellationToken.None);
            _chunks.Register(hex, upload);
        }

        ulong start = _offset;
        _offset += (ulong)size;
        _count++;
        _csum.Add(_offset, digest);
        _appends.Writer.TryWrite(new PendingAppend(hex, start, upload));
        _fill = 0;
    }

    private async Task UploadAsync(byte[] digest, byte[] rented, int size)
    {
        try
        {
            byte[] blob = DataBlob.Encode(rented.AsSpan(0, size), key: _key);
            if (_throttle is not null) await _throttle.WaitAsync(blob.Length, _ct);
            await _session.UploadChunkAsync(_wid, digest, blob, size, _ct);
            _stats.AddNew(size, blob.Length);
        }
        catch (Exception ex)
        {
            _fault ??= ex;
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            _inflight.Release();
        }
    }

    private async Task AppendLoopAsync()
    {
        var digests = new List<string>(AppendBatch);
        var offsets = new List<ulong>(AppendBatch);
        var reader = _appends.Reader;
        try
        {
            while (await reader.WaitToReadAsync(_ct))
            {
                while (reader.TryRead(out var item))
                {
                    await item.Upload.WaitAsync(_ct);
                    digests.Add(item.DigestHex);
                    offsets.Add(item.Start);
                    if (digests.Count >= AppendBatch) await FlushAsync();
                }
                // Channel momentarily empty: flush what we have so the server keeps pace.
                if (digests.Count > 0) await FlushAsync();
            }
        }
        catch (Exception ex)
        {
            _fault ??= ex;
            throw;
        }

        async Task FlushAsync()
        {
            await _session.AppendDynamicAsync(_wid, [.. digests], [.. offsets], _ct);
            digests.Clear();
            offsets.Clear();
        }
    }

    /// <summary>Flushes the last chunk, waits for uploads and appends, and closes the index.</summary>
    public async Task<ManifestFile> CloseAsync()
    {
        ThrowIfFaulted();
        Commit();
        _appends.Writer.TryComplete();
        await _appender;
        ThrowIfFaulted();
        string csum = _csum.FinishHex();
        await _session.CloseDynamicAsync(_wid, _count, _offset, csum, _ct);
        return new ManifestFile(ArchiveName, _key is null ? CryptModes.None : CryptModes.Encrypt, _offset, csum);
    }

    private void ThrowIfFaulted()
    {
        _ct.ThrowIfCancellationRequested();
        if (_fault is { } f) throw new IOException($"Upload of {ArchiveName} failed: {f.Message}", f);
    }

    public async ValueTask DisposeAsync()
    {
        _appends.Writer.TryComplete();
        try { await _appender; } catch { /* reported through CloseAsync or the fault */ }
        _csum.Dispose();
        _inflight.Dispose();
    }

    private readonly record struct PendingAppend(string DigestHex, ulong Start, Task Upload);
}
