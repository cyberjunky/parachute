using System.Buffers.Binary;
using System.Text;

namespace Pbs.Core.Pxar;

/// <summary>
/// Streaming pxar writer. The caller drives a depth-first walk:
/// <c>BeginDirectory / BeginFile+WritePayload+EndFile / EndDirectory</c>.
/// Every directory is closed with a goodbye table (casync-style binary search tree of name hashes)
/// so readers can seek directly to any entry.
/// <para>
/// With a payload sink the archive is split (pxar format version 2, as written by
/// proxmox-backup-client in "metadata" change-detection mode): the metadata stream (.mpxar) holds
/// the tree with a PAYLOAD_REF per file, and the payload stream (.ppxar) holds the file contents.
/// <see cref="AddPayloadRef"/> then records a file whose contents are already in the payload stream,
/// for example chunks reused from the previous snapshot.
/// </para>
/// </summary>
public sealed class PxarEncoder
{
    private readonly Action<ReadOnlySpan<byte>> _sink;
    private readonly Action<ReadOnlySpan<byte>>? _payloadSink;
    private readonly Stack<DirState> _dirs = new();
    private ulong _pos;
    private ulong _payloadPos;
    private ulong? _lastPayloadRef;

    private FileState? _file;

    public PxarEncoder(Action<ReadOnlySpan<byte>> sink, PxarStat rootStat, Action<ReadOnlySpan<byte>>? payloadSink = null)
    {
        _sink = sink;
        _payloadSink = payloadSink;
        if (!rootStat.IsDirectory) throw new ArgumentException("Archive root must be a directory.");
        if (payloadSink is not null)
        {
            Span<byte> marker = stackalloc byte[PxarFormat.HeaderSize];
            PxarFormat.WriteHeader(marker, PxarFormat.PayloadStartMarker, PxarFormat.HeaderSize);
            EmitPayload(marker);

            Span<byte> version = stackalloc byte[PxarFormat.HeaderSize + 8];
            PxarFormat.WriteHeader(version, PxarFormat.FormatVersion, (ulong)version.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(version[PxarFormat.HeaderSize..], PxarFormat.Version2);
            Emit(version);
        }
        // As in pxar, the root's goodbye tail points at offset 0 (readers skip the version record).
        _dirs.Push(new DirState(fileStart: 0, entryStart: 0, nameHash: 0));
        WriteEntry(rootStat);
    }

    /// <summary>Bytes written so far (metadata stream when split).</summary>
    public ulong Position => _pos;

    public bool IsSplit => _payloadSink is not null;

    /// <summary>Current position in the payload stream (split archives).</summary>
    public ulong PayloadPosition => _payloadPos;

    /// <summary>
    /// Moves the payload position past <paramref name="bytes"/> that were placed in the payload stream
    /// without this encoder (reused chunks).
    /// </summary>
    public void AdvancePayload(ulong bytes)
    {
        EnsureSplit();
        EnsureNoOpenFile();
        _payloadPos += bytes;
    }

    /// <summary>
    /// Adds a regular file whose PAYLOAD record (header and contents) already sits at
    /// <paramref name="payloadOffset"/> in the payload stream.
    /// </summary>
    public void AddPayloadRef(string name, PxarStat stat, ulong size, ulong payloadOffset)
    {
        EnsureSplit();
        EnsureNoOpenFile();
        if (!stat.IsRegularFile) throw new ArgumentException("Stat is not a regular file.", nameof(stat));
        if (payloadOffset + PxarFormat.HeaderSize + size > _payloadPos)
            throw new InvalidOperationException("Payload reference points past the payload written so far.");
        byte[] utf8 = EncodeName(name);
        ulong fileStart = _pos;
        WriteFilename(utf8);
        WriteEntry(stat);
        WritePayloadRef(payloadOffset, size);
        _dirs.Peek().Items.Add(new GoodbyeItem(PxarFormat.HashFilename(utf8), fileStart, _pos - fileStart));
    }

    public int Depth => _dirs.Count;

    public void BeginDirectory(string name, PxarStat stat)
    {
        EnsureNoOpenFile();
        if (!stat.IsDirectory) throw new ArgumentException("Stat is not a directory.", nameof(stat));
        byte[] utf8 = EncodeName(name);
        ulong fileStart = _pos;
        WriteFilename(utf8);
        ulong entryStart = _pos;
        WriteEntry(stat);
        _dirs.Push(new DirState(fileStart, entryStart, PxarFormat.HashFilename(utf8)));
    }

    public void EndDirectory()
    {
        EnsureNoOpenFile();
        if (_dirs.Count <= 1) throw new InvalidOperationException("Use Finish() to close the root directory.");
        var dir = _dirs.Pop();
        WriteGoodbye(dir);
        _dirs.Peek().Items.Add(new GoodbyeItem(dir.NameHash, dir.FileStart, _pos - dir.FileStart));
    }

    /// <summary>Writes the headers for a regular file; follow with exactly <paramref name="size"/> payload bytes.</summary>
    public void BeginFile(string name, PxarStat stat, ulong size)
    {
        EnsureNoOpenFile();
        if (!stat.IsRegularFile) throw new ArgumentException("Stat is not a regular file.", nameof(stat));
        byte[] utf8 = EncodeName(name);
        ulong fileStart = _pos;
        Span<byte> hdr = stackalloc byte[PxarFormat.HeaderSize];
        PxarFormat.WriteHeader(hdr, PxarFormat.Payload, (ulong)PxarFormat.HeaderSize + size);
        if (_payloadSink is null)
        {
            WriteFilename(utf8);
            WriteEntry(stat);
            Emit(hdr);
        }
        else
        {
            // The metadata follows in EndFile, when it is known whether the contents are complete.
            EmitPayload(hdr);
        }
        _file = new FileState(utf8, stat, fileStart, _payloadPos - PxarFormat.HeaderSize, size);
    }

    public void WritePayload(ReadOnlySpan<byte> data)
    {
        var f = _file ?? throw new InvalidOperationException("No file is open.");
        if (f.Written + (ulong)data.Length > f.Size)
            throw new InvalidOperationException("Payload exceeds the declared file size.");
        if (_payloadSink is null) Emit(data); else EmitPayload(data);
        f.Written += (ulong)data.Length;
    }

    /// <summary>Remaining payload bytes for the open file.</summary>
    public ulong PayloadRemaining => _file is { } f ? f.Size - f.Written : 0;

    public void EndFile() => EndFile(incomplete: false);

    /// <summary>Ends the file. With <paramref name="incomplete"/> a split archive marks it, so that its contents are not reused.</summary>
    public void EndFile(bool incomplete)
    {
        var f = _file ?? throw new InvalidOperationException("No file is open.");
        if (f.Written != f.Size)
            throw new InvalidOperationException($"File payload incomplete ({f.Written} of {f.Size} bytes).");
        _file = null;
        if (_payloadSink is not null)
        {
            // Metadata gets a reference to the PAYLOAD record in the payload stream.
            WriteFilename(f.Name);
            WriteEntry(incomplete ? f.Stat.AsIncomplete() : f.Stat);
            WritePayloadRef(f.PayloadStart, f.Size);
        }
        // Split: the goodbye item covers the metadata record only (as pxar's add_payload_ref does).
        _dirs.Peek().Items.Add(new GoodbyeItem(PxarFormat.HashFilename(f.Name), f.FileStart, _pos - f.FileStart));
    }

    /// <summary>Closes the root directory. The archive is complete afterwards.</summary>
    public void Finish()
    {
        EnsureNoOpenFile();
        if (_dirs.Count != 1) throw new InvalidOperationException("Archive has unclosed directories.");
        WriteGoodbye(_dirs.Pop());
        if (_payloadSink is not null)
        {
            Span<byte> marker = stackalloc byte[PxarFormat.HeaderSize];
            PxarFormat.WriteHeader(marker, PxarFormat.PayloadTailMarker, PxarFormat.HeaderSize);
            EmitPayload(marker);
        }
    }

    private void WritePayloadRef(ulong offset, ulong size)
    {
        if (_lastPayloadRef is { } last && offset <= last)
            throw new InvalidOperationException($"Payload references must increase ({offset} after {last}).");
        _lastPayloadRef = offset;
        Span<byte> buf = stackalloc byte[PxarFormat.HeaderSize + PxarFormat.PayloadRefSize];
        PxarFormat.WriteHeader(buf, PxarFormat.PayloadRef, (ulong)buf.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[16..], offset);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[24..], size);
        Emit(buf);
    }

    private void WriteGoodbye(DirState dir)
    {
        ulong goodbyeStart = _pos;
        var sorted = dir.Items.ToArray();
        Array.Sort(sorted, static (a, b) => a.Hash.CompareTo(b.Hash));
        var tree = new GoodbyeItem[sorted.Length];
        GoodbyeTree.Build(sorted, tree);

        ulong size = (ulong)(PxarFormat.HeaderSize + PxarFormat.GoodbyeItemSize * (tree.Length + 1));
        var buf = new byte[size];
        PxarFormat.WriteHeader(buf, PxarFormat.Goodbye, size);
        int off = PxarFormat.HeaderSize;
        foreach (var item in tree)
        {
            WriteItem(buf.AsSpan(off), item.Hash, goodbyeStart - item.Start, item.Size);
            off += PxarFormat.GoodbyeItemSize;
        }
        WriteItem(buf.AsSpan(off), PxarFormat.GoodbyeTailMarker, goodbyeStart - dir.EntryStart, size);
        Emit(buf);

        static void WriteItem(Span<byte> dst, ulong hash, ulong offset, ulong size)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(dst, hash);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[8..], offset);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[16..], size);
        }
    }

    private void WriteFilename(byte[] utf8)
    {
        int len = PxarFormat.HeaderSize + utf8.Length + 1;
        Span<byte> buf = len <= 1024 ? stackalloc byte[len] : new byte[len];
        PxarFormat.WriteHeader(buf, PxarFormat.Filename, (ulong)len);
        utf8.CopyTo(buf[PxarFormat.HeaderSize..]);
        buf[^1] = 0;
        Emit(buf);
    }

    private void WriteEntry(PxarStat stat)
    {
        Span<byte> buf = stackalloc byte[PxarFormat.HeaderSize + PxarFormat.StatSize];
        PxarFormat.WriteHeader(buf, PxarFormat.Entry, (ulong)buf.Length);
        stat.WriteTo(buf[PxarFormat.HeaderSize..]);
        Emit(buf);
    }

    private void Emit(ReadOnlySpan<byte> data)
    {
        _sink(data);
        _pos += (ulong)data.Length;
    }

    private void EmitPayload(ReadOnlySpan<byte> data)
    {
        _payloadSink!(data);
        _payloadPos += (ulong)data.Length;
    }

    private void EnsureSplit()
    {
        if (_payloadSink is null) throw new InvalidOperationException("Only split archives have a payload stream.");
    }

    private void EnsureNoOpenFile()
    {
        if (_file is not null) throw new InvalidOperationException("A file is still open.");
    }

    private static byte[] EncodeName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            throw new ArgumentException($"Invalid pxar file name '{name}'.", nameof(name));
        return Encoding.UTF8.GetBytes(name);
    }

    private sealed class DirState(ulong fileStart, ulong entryStart, ulong nameHash)
    {
        public ulong FileStart { get; } = fileStart;
        public ulong EntryStart { get; } = entryStart;
        public ulong NameHash { get; } = nameHash;
        public List<GoodbyeItem> Items { get; } = [];
    }

    private sealed class FileState(byte[] name, PxarStat stat, ulong fileStart, ulong payloadStart, ulong size)
    {
        public byte[] Name { get; } = name;
        public PxarStat Stat { get; } = stat;
        public ulong FileStart { get; } = fileStart;
        /// <summary>Split archives: where the PAYLOAD record starts in the payload stream.</summary>
        public ulong PayloadStart { get; } = payloadStart;
        public ulong Size { get; } = size;
        public ulong Written { get; set; }
    }
}

/// <summary>A goodbye-table record. <see cref="Start"/> is absolute while encoding.</summary>
public readonly record struct GoodbyeItem(ulong Hash, ulong Start, ulong Size);

/// <summary>
/// Lays a hash-sorted array out as an implicit binary search tree (Eytzinger order),
/// matching casync's ca_make_bst / pxar's binary_tree_array.
/// </summary>
public static class GoodbyeTree
{
    public static void Build<T>(ReadOnlySpan<T> sorted, Span<T> output)
    {
        if (sorted.Length == 0) return;
        int e = 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)sorted.Length); // floor(log2 n) + 1
        Inner(sorted, e, output, 0);
    }

    private static void Inner<T>(ReadOnlySpan<T> input, int e, Span<T> output, int i)
    {
        int n = input.Length;
        if (n == 0) return;
        long p = 1L << (e - 1);
        long q = 1L << e;
        long k = n >= p - 1 + p / 2
            ? (q - 2) / 2
            : (q - 2) / 2 - (p - 1 + p / 2 - n);
        output[i] = input[(int)k];
        Inner(input[..(int)k], e - 1, output, i * 2 + 1);
        Inner(input[((int)k + 1)..], e - 1, output, i * 2 + 2);
    }

    /// <summary>Searches a tree-ordered table for <paramref name="hash"/>; returns all matching indices.</summary>
    public static IEnumerable<int> Search(IReadOnlyList<ulong> treeHashes, ulong hash)
    {
        // Collisions are rare; a full scan of equal hashes keeps this simple and correct.
        int i = 0;
        while (i < treeHashes.Count)
        {
            ulong h = treeHashes[i];
            if (hash == h) break;
            i = hash < h ? 2 * i + 1 : 2 * i + 2;
        }
        if (i >= treeHashes.Count) yield break;
        for (int j = 0; j < treeHashes.Count; j++)
            if (treeHashes[j] == hash) yield return j;
    }
}
