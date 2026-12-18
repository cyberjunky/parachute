using System.Buffers.Binary;
using System.Text;
using Pbs.Core.Restore;

namespace Pbs.Core.Pxar;

public enum PxarKind { Directory, File, Symlink, Hardlink, Device, Other }

/// <summary>An entry located in a pxar archive.</summary>
public sealed record PxarEntry(
    string Name,
    string Path,
    PxarKind Kind,
    PxarStat Stat,
    long Start,
    long End,
    long PayloadOffset,
    long Size,
    string? LinkTarget,
    bool InPayloadArchive = false)
{
    public bool IsDirectory => Kind == PxarKind.Directory;

    /// <summary>Split archives: offset of the file's PAYLOAD record in the payload stream.</summary>
    public long PayloadRecordOffset => PayloadOffset - PxarFormat.HeaderSize;
}

/// <summary>
/// Random-access pxar reader. Directories are listed from their goodbye tables, so only the
/// metadata of the visited folders is read, never the whole archive.
/// For a split archive pass the metadata (.mpxar) stream as <paramref name="source"/> and the
/// payload (.ppxar) stream as <paramref name="payload"/>.
/// </summary>
public sealed class PxarReader(IRandomReader source, IRandomReader? payload = null)
{
    private readonly IRandomReader _src = source;
    private readonly IRandomReader? _payload = payload;

    public long Length => _src.Length;

    public async Task<PxarEntry> GetRootAsync(CancellationToken ct = default)
    {
        long pos = 0;
        while (true)
        {
            var (type, size) = await ReadHeaderAsync(pos, ct);
            if (type is PxarFormat.FormatVersion)
            {
                var v = await ReadAsync(pos + 16, (int)size - 16, ct);
                ulong version = BinaryPrimitives.ReadUInt64LittleEndian(v);
                if (version is not (1 or PxarFormat.Version2))
                    throw new NotSupportedException($"Unknown pxar format version {version}.");
                pos += (long)size;
                continue;
            }
            if (type is PxarFormat.Prelude) { pos += (long)size; continue; }
            if (type is not (PxarFormat.Entry or PxarFormat.EntryV1))
                throw new InvalidDataException("The archive does not start with a pxar entry.");
            var stat = await ReadStatAsync(pos, type, size, ct);
            if (!stat.IsDirectory) throw new InvalidDataException("The archive root is not a directory.");
            return new PxarEntry("", "/", PxarKind.Directory, stat, 0, _src.Length, 0, 0, null);
        }
    }

    /// <summary>Lists the direct children of a directory, sorted by name.</summary>
    public async Task<List<PxarEntry>> ListAsync(PxarEntry dir, CancellationToken ct = default)
    {
        if (!dir.IsDirectory) throw new ArgumentException("Not a directory.", nameof(dir));

        var tail = await ReadAsync(dir.End - PxarFormat.GoodbyeItemSize, PxarFormat.GoodbyeItemSize, ct);
        if (BinaryPrimitives.ReadUInt64LittleEndian(tail) != PxarFormat.GoodbyeTailMarker)
            throw new InvalidDataException($"Missing goodbye table at the end of '{dir.Path}'.");
        long tableSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail[16..]);
        long goodbyeStart = dir.End - tableSize;
        if (tableSize < PxarFormat.HeaderSize + PxarFormat.GoodbyeItemSize || goodbyeStart < dir.Start)
            throw new InvalidDataException($"Corrupt goodbye table in '{dir.Path}'.");

        var table = await ReadAsync(goodbyeStart, (int)tableSize, ct);
        if (BinaryPrimitives.ReadUInt64LittleEndian(table) != PxarFormat.Goodbye)
            throw new InvalidDataException($"Corrupt goodbye table in '{dir.Path}'.");

        int items = (int)((tableSize - PxarFormat.HeaderSize) / PxarFormat.GoodbyeItemSize) - 1;
        var result = new List<PxarEntry>(items);
        for (int k = 0; k < items; k++)
        {
            var item = table.AsSpan(PxarFormat.HeaderSize + k * PxarFormat.GoodbyeItemSize);
            long offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(item[8..]);
            long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(item[16..]);
            long start = goodbyeStart - offset;
            // Every child must lie inside this directory, before its goodbye table. One exception: for a file in a split
            // archive, proxmox-backup-client also counts the contents, which are in the payload archive.
            if (offset <= 0 || size <= 0 || start < dir.Start || start >= goodbyeStart)
                throw new InvalidDataException($"Corrupt goodbye table in '{dir.Path}'.");
            bool beyond = size > goodbyeStart - start;
            var entry = await ReadEntryAsync(start, beyond ? goodbyeStart : start + size, dir.Path, ct);
            if (beyond && !entry.InPayloadArchive) throw new InvalidDataException($"Corrupt goodbye table in '{dir.Path}'.");
            result.Add(entry);
        }
        result.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return result;
    }

    /// <summary>Resolves "/a/b/c" (case-sensitive, as stored).</summary>
    public async Task<PxarEntry?> LookupAsync(string path, CancellationToken ct = default)
    {
        var current = await GetRootAsync(ct);
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!current.IsDirectory) return null;
            var match = (await ListAsync(current, ct)).FirstOrDefault(e => e.Name == part);
            if (match is null) return null;
            current = match;
        }
        return current;
    }

    /// <summary>Copies a file's contents to <paramref name="destination"/>.</summary>
    public async Task CopyPayloadAsync(PxarEntry file, Stream destination, Action<int>? progress, CancellationToken ct)
    {
        if (file.Kind != PxarKind.File) throw new ArgumentException("Not a regular file.", nameof(file));
        var src = _src;
        if (file.InPayloadArchive)
        {
            src = _payload ?? throw new InvalidOperationException("This split archive was opened without its payload archive.");
            var header = await ReadAsync(src, file.PayloadRecordOffset, PxarFormat.HeaderSize, ct);
            if (BinaryPrimitives.ReadUInt64LittleEndian(header) != PxarFormat.Payload
                || BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8)) != (ulong)file.Size + PxarFormat.HeaderSize)
                throw new InvalidDataException($"The payload of '{file.Path}' does not match its reference.");
        }
        var buffer = new byte[1024 * 1024];
        long pos = file.PayloadOffset, end = file.PayloadOffset + file.Size;
        while (pos < end)
        {
            int n = (int)Math.Min(buffer.Length, end - pos);
            await src.ReadExactlyAsync(pos, buffer.AsMemory(0, n), ct);
            await destination.WriteAsync(buffer.AsMemory(0, n), ct);
            pos += n;
            progress?.Invoke(n);
        }
    }

    /// <summary>Longest file name accepted (Linux allows 255 bytes; anything far beyond is corruption).</summary>
    internal const int MaxNameBytes = 4096;

    private async Task<PxarEntry> ReadEntryAsync(long start, long end, string parentPath, CancellationToken ct)
    {
        var (type, size) = await ReadHeaderAsync(start, end, ct);
        if (type != PxarFormat.Filename) throw new InvalidDataException($"Expected a file name at offset {start}.");
        if (size - 16 > MaxNameBytes) throw new InvalidDataException($"Implausible file name length at offset {start}.");
        var nameBytes = await ReadAsync(start + 16, (int)size - 16, ct);
        string name = Encoding.UTF8.GetString(nameBytes.AsSpan(0, Math.Max(0, nameBytes.Length - 1)));
        string path = parentPath.TrimEnd('/') + "/" + name;
        long pos = start + (long)size;

        (type, size) = await ReadHeaderAsync(pos, end, ct);
        if (type == PxarFormat.Hardlink)
        {
            if (size - 16 < 8) throw new InvalidDataException($"Truncated hard link record for '{path}'.");
            var data = await ReadAsync(pos + 16, (int)size - 16, ct);
            string target = Encoding.UTF8.GetString(data.AsSpan(8).TrimEnd((byte)0));
            return new PxarEntry(name, path, PxarKind.Hardlink, default, start, end, 0, 0, target);
        }
        if (type is not (PxarFormat.Entry or PxarFormat.EntryV1))
            throw new InvalidDataException($"Expected an entry record for '{path}'.");
        var stat = await ReadStatAsync(pos, type, size, ct);
        pos += (long)size;

        if (stat.IsDirectory)
            return new PxarEntry(name, path, PxarKind.Directory, stat, start, end, 0, 0, null);

        // Skip optional metadata (xattrs, ACLs, capabilities, quota) up to the content record.
        while (pos < end)
        {
            (type, size) = await ReadHeaderAsync(pos, end, ct);
            switch (type)
            {
                case PxarFormat.Payload:
                    return new PxarEntry(name, path, PxarKind.File, stat, start, end, pos + 16, (long)size - 16, null);
                case PxarFormat.PayloadRef:
                {
                    if ((int)size - 16 < PxarFormat.PayloadRefSize) throw new InvalidDataException($"Truncated payload reference for '{path}'.");
                    var data = await ReadAsync(pos + 16, PxarFormat.PayloadRefSize, ct);
                    ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(data);
                    ulong length = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8));
                    // The referenced record (header + data) must lie inside the payload archive.
                    ulong payloadLength = (ulong)(_payload?.Length ?? 0);
                    if (_payload is not null && (offset > payloadLength || length > payloadLength - offset
                        || PxarFormat.HeaderSize > payloadLength - offset - length))
                        throw new InvalidDataException($"The payload reference of '{path}' points outside the archive.");
                    return new PxarEntry(name, path, PxarKind.File, stat, start, end, (long)offset + PxarFormat.HeaderSize, (long)length, null, InPayloadArchive: true);
                }
                case PxarFormat.Symlink:
                {
                    var data = await ReadAsync(pos + 16, (int)size - 16, ct);
                    return new PxarEntry(name, path, PxarKind.Symlink, stat, start, end, 0, 0,
                        Encoding.UTF8.GetString(data.AsSpan().TrimEnd((byte)0)));
                }
                case PxarFormat.Device:
                    return new PxarEntry(name, path, PxarKind.Device, stat, start, end, 0, 0, null);
                case PxarFormat.XAttr or PxarFormat.AclUser or PxarFormat.AclGroup or PxarFormat.AclGroupObj
                    or PxarFormat.AclDefault or PxarFormat.AclDefaultUser or PxarFormat.AclDefaultGroup
                    or PxarFormat.FCaps or PxarFormat.QuotaProjId:
                    pos += (long)size;
                    continue;
                default:
                    return new PxarEntry(name, path, PxarKind.Other, stat, start, end, 0, 0, null);
            }
        }
        // FIFOs and sockets carry no content record.
        return new PxarEntry(name, path, PxarKind.Other, stat, start, end, 0, 0, null);
    }

    private async Task<PxarStat> ReadStatAsync(long pos, ulong type, ulong size, CancellationToken ct)
    {
        bool v1 = type == PxarFormat.EntryV1;
        int need = v1 ? PxarFormat.StatV1Size : PxarFormat.StatSize;
        if ((int)size - 16 < need) throw new InvalidDataException("Truncated entry record.");
        var data = await ReadAsync(pos + 16, need, ct);
        return PxarStat.Read(data, v1);
    }

    private Task<(ulong Type, ulong Size)> ReadHeaderAsync(long pos, CancellationToken ct) => ReadHeaderAsync(pos, _src.Length, ct);

    /// <summary>Reads a record header; the whole record must end at or before <paramref name="limit"/>.</summary>
    private async Task<(ulong Type, ulong Size)> ReadHeaderAsync(long pos, long limit, CancellationToken ct)
    {
        limit = Math.Min(limit, _src.Length);
        if (pos < 0 || limit - pos < 16) throw new InvalidDataException($"Corrupt pxar header at offset {pos}.");
        var h = await ReadAsync(pos, 16, ct);
        ulong type = BinaryPrimitives.ReadUInt64LittleEndian(h);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(8));
        if (size < 16 || size > (ulong)(limit - pos)) throw new InvalidDataException($"Corrupt pxar header at offset {pos}.");
        return (type, size);
    }

    private Task<byte[]> ReadAsync(long pos, int length, CancellationToken ct) => ReadAsync(_src, pos, length, ct);

    private static async Task<byte[]> ReadAsync(IRandomReader src, long pos, int length, CancellationToken ct)
    {
        if (length < 0 || length > 64 * 1024 * 1024) throw new InvalidDataException($"Implausible record length {length}.");
        var buf = new byte[length];
        await src.ReadExactlyAsync(pos, buf, ct);
        return buf;
    }
}
