using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Pbs.Core.Formats;

/// <summary>
/// A .didx file: 4096-byte header followed by (end offset u64 LE, SHA-256 digest) records.
/// </summary>
public sealed class DynamicIndex
{
    public const int HeaderSize = 4096;
    public const int EntrySize = 40;
    public static ReadOnlySpan<byte> Magic => [28, 145, 78, 165, 25, 186, 179, 205];

    private readonly ulong[] _ends;
    private readonly byte[] _digests;

    private DynamicIndex(ulong[] ends, byte[] digests, Guid uuid, DateTimeOffset created)
    {
        _ends = ends;
        _digests = digests;
        Uuid = uuid;
        Created = created;
    }

    public Guid Uuid { get; }
    public DateTimeOffset Created { get; }
    public int Count => _ends.Length;
    public long Size => _ends.Length == 0 ? 0 : (long)_ends[^1];

    public long ChunkStart(int index) => index == 0 ? 0 : (long)_ends[index - 1];
    public long ChunkEnd(int index) => (long)_ends[index];
    public ReadOnlySpan<byte> Digest(int index) => _digests.AsSpan(index * 32, 32);
    public string DigestHex(int index) => Convert.ToHexStringLower(Digest(index));

    public IEnumerable<byte[]> Digests()
    {
        for (int i = 0; i < Count; i++) yield return Digest(i).ToArray();
    }

    /// <summary>Returns the index of the chunk containing <paramref name="offset"/>.</summary>
    public int FindChunk(long offset)
    {
        if (offset < 0 || offset >= Size) throw new ArgumentOutOfRangeException(nameof(offset));
        int lo = 0, hi = _ends.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if ((ulong)offset < _ends[mid]) hi = mid; else lo = mid + 1;
        }
        return lo;
    }

    /// <summary>The checksum the manifest has for this index, computed from its records.</summary>
    public string ChecksumHex()
    {
        using var csum = new DynamicIndexChecksum();
        for (int i = 0; i < Count; i++) csum.Add(_ends[i], Digest(i));
        return csum.FinishHex();
    }

    public static bool HasMagic(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..8].SequenceEqual(Magic);

    public static DynamicIndex Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize || !HasMagic(data))
            throw new InvalidDataException("Not a dynamic index (.didx) file.");
        var body = data[HeaderSize..];
        if (body.Length % EntrySize != 0)
            throw new InvalidDataException("Dynamic index has a truncated entry table.");

        int count = body.Length / EntrySize;
        var ends = new ulong[count];
        var digests = new byte[count * 32];
        ulong previous = 0;
        for (int i = 0; i < count; i++)
        {
            var rec = body.Slice(i * EntrySize, EntrySize);
            ulong end = BinaryPrimitives.ReadUInt64LittleEndian(rec);
            if (end <= previous && i > 0 || end == 0)
                throw new InvalidDataException("Dynamic index offsets are not increasing.");
            ends[i] = previous = end;
            rec[8..].CopyTo(digests.AsSpan(i * 32));
        }

        var uuid = new Guid(data.Slice(8, 16), bigEndian: true);
        long ctime = BinaryPrimitives.ReadInt64LittleEndian(data[24..]);
        return new DynamicIndex(ends, digests, uuid, DateTimeOffset.FromUnixTimeSeconds(ctime));
    }
}

/// <summary>
/// Incremental checksum PBS expects when closing a dynamic index:
/// SHA-256 over every (end offset u64 LE ‖ digest) record.
/// </summary>
public sealed class DynamicIndexChecksum : IDisposable
{
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public void Add(ulong endOffset, ReadOnlySpan<byte> digest)
    {
        Span<byte> rec = stackalloc byte[40];
        BinaryPrimitives.WriteUInt64LittleEndian(rec, endOffset);
        digest.CopyTo(rec[8..]);
        _sha.AppendData(rec);
    }

    public string FinishHex() => Convert.ToHexStringLower(_sha.GetHashAndReset());

    public void Dispose() => _sha.Dispose();
}
