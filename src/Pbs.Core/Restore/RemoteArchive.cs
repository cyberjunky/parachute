using System.Collections.Concurrent;
using Pbs.Core.Formats;
using Pbs.Core.Protocol;

namespace Pbs.Core.Restore;

/// <summary>Random-access byte source.</summary>
public interface IRandomReader
{
    long Length { get; }
    ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken ct);
}

/// <summary>
/// Presents a dynamic-index archive on the server as a random-access byte range.
/// Chunks are fetched on demand over the reader session, verified, kept in a small LRU cache
/// and read ahead when access is sequential.
/// </summary>
public sealed class RemoteArchive : IRandomReader
{
    private readonly BackupReaderSession _session;
    private readonly DynamicIndex _index;
    private readonly CryptKey? _key;
    private readonly int _capacity;
    private readonly int _readAhead;
    private readonly ConcurrentDictionary<int, Lazy<Task<byte[]>>> _inflight = new();
    private readonly Dictionary<int, LinkedListNode<(int Index, byte[] Data)>> _cache = [];
    private readonly LinkedList<(int Index, byte[] Data)> _lru = new();
    private readonly Lock _lock = new();
    private int _lastChunk = -1;
    private long _downloaded;

    public RemoteArchive(BackupReaderSession session, DynamicIndex index, CryptKey? key = null, int cacheChunks = 24, int readAhead = 4)
    {
        _session = session;
        _index = index;
        _key = key;
        _capacity = Math.Max(4, cacheChunks);
        _readAhead = readAhead;
    }

    public long Length => _index.Size;
    public long BytesDownloaded => Interlocked.Read(ref _downloaded);

    public async ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        if (offset < 0 || offset + buffer.Length > Length)
            throw new EndOfStreamException($"Read beyond the end of the archive ({offset}+{buffer.Length} > {Length}).");
        while (!buffer.IsEmpty)
        {
            int i = _index.FindChunk(offset);
            byte[] chunk = await GetChunkAsync(i, ct);
            long chunkStart = _index.ChunkStart(i);
            int within = (int)(offset - chunkStart);
            int n = Math.Min(buffer.Length, chunk.Length - within);
            chunk.AsSpan(within, n).CopyTo(buffer.Span);
            buffer = buffer[n..];
            offset += n;
        }
    }

    private async Task<byte[]> GetChunkAsync(int i, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(i, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                MaybeReadAhead(i);
                return node.Value.Data;
            }
        }
        var data = await Fetch(i).WaitAsync(ct);
        lock (_lock) MaybeReadAhead(i);
        return data;
    }

    /// <summary>On sequential access, start downloading the next chunks in the background.</summary>
    private void MaybeReadAhead(int i)
    {
        bool sequential = i == _lastChunk + 1 || i == _lastChunk;
        _lastChunk = i;
        if (!sequential || _readAhead == 0) return;
        for (int k = i + 1; k <= Math.Min(_index.Count - 1, i + _readAhead); k++)
            if (!_cache.ContainsKey(k)) _ = Fetch(k);
    }

    private Task<byte[]> Fetch(int i)
    {
        var lazy = _inflight.GetOrAdd(i, idx => new Lazy<Task<byte[]>>(() => DownloadAsync(idx)));
        return lazy.Value;
    }

    private async Task<byte[]> DownloadAsync(int i)
    {
        try
        {
            byte[] data = await _session.GetChunkAsync(_index.Digest(i).ToArray(), _key);
            long expected = _index.ChunkEnd(i) - _index.ChunkStart(i);
            if (data.Length != expected)
                throw new InvalidDataException($"Chunk {i} has {data.Length} bytes, index says {expected}.");
            Interlocked.Add(ref _downloaded, data.Length);
            lock (_lock)
            {
                if (!_cache.ContainsKey(i))
                {
                    _cache[i] = _lru.AddFirst((i, data));
                    while (_cache.Count > _capacity)
                    {
                        var last = _lru.Last!;
                        _lru.RemoveLast();
                        _cache.Remove(last.Value.Index);
                    }
                }
            }
            return data;
        }
        finally
        {
            _inflight.TryRemove(i, out _);
        }
    }
}
