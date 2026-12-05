using System.Buffers;
using System.Buffers.Binary;

namespace Pbs.Core.Formats;

/// <summary>
/// Writes catalog.pcat1 (file list used by the PBS web UI file browser).
/// Directory tables are emitted when a directory ends, children before parents;
/// the file ends with the u64 offset of the root table.
/// </summary>
public sealed class CatalogWriter
{
    public static ReadOnlySpan<byte> Magic => [145, 253, 96, 249, 196, 103, 88, 213];

    private readonly Action<ReadOnlySpan<byte>> _sink;
    private readonly Stack<DirInfo> _stack = new();
    private ulong _pos;
    private bool _finished;

    public CatalogWriter(Action<ReadOnlySpan<byte>> sink)
    {
        _sink = sink;
        _sink(Magic);
        _pos = (ulong)Magic.Length;
        _stack.Push(new DirInfo([]));
    }

    public void StartDirectory(ReadOnlySpan<byte> name) => _stack.Push(new DirInfo(name.ToArray()));

    public void EndDirectory()
    {
        if (_stack.Count <= 1) throw new InvalidOperationException("Unbalanced catalog EndDirectory.");
        var dir = _stack.Pop();
        ulong start = _pos;
        Write(dir.Encode(start));
        _stack.Peek().Entries.Add(new Entry(EntryKind.Directory, dir.Name, start, 0, 0));
    }

    public void AddFile(ReadOnlySpan<byte> name, ulong size, long mtimeSeconds) =>
        _stack.Peek().Entries.Add(new Entry(EntryKind.File, name.ToArray(), 0, size, mtimeSeconds));

    public void AddSymlink(ReadOnlySpan<byte> name) =>
        _stack.Peek().Entries.Add(new Entry(EntryKind.Symlink, name.ToArray(), 0, 0, 0));

    public void Finish()
    {
        if (_finished) return;
        if (_stack.Count != 1) throw new InvalidOperationException("Catalog has unclosed directories.");
        var root = _stack.Pop();
        ulong start = _pos;
        Write(root.Encode(start));
        Span<byte> ptr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(ptr, start);
        Write(ptr);
        _finished = true;
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        _sink(data);
        _pos += (ulong)data.Length;
    }

    private enum EntryKind : byte { Directory = (byte)'d', File = (byte)'f', Symlink = (byte)'l' }

    private readonly record struct Entry(EntryKind Kind, byte[] Name, ulong Start, ulong Size, long MTime);

    private sealed class DirInfo(byte[] name)
    {
        public byte[] Name { get; } = name;
        public List<Entry> Entries { get; } = [];

        public byte[] Encode(ulong tableStart)
        {
            var table = new ArrayBufferWriter<byte>(64 + Entries.Count * 32);
            WriteU64(table, (ulong)Entries.Count);
            foreach (var e in Entries)
            {
                table.Write([(byte)e.Kind]);
                WriteU64(table, (ulong)e.Name.Length);
                table.Write(e.Name);
                switch (e.Kind)
                {
                    case EntryKind.Directory:
                        WriteU64(table, tableStart - e.Start);
                        break;
                    case EntryKind.File:
                        WriteU64(table, e.Size);
                        WriteI64(table, e.MTime);
                        break;
                }
            }
            var data = new ArrayBufferWriter<byte>(table.WrittenCount + 10);
            WriteU64(data, (ulong)table.WrittenCount);
            data.Write(table.WrittenSpan);
            return data.WrittenSpan.ToArray();
        }
    }

    /// <summary>7-bit little-endian varint (continuation bit 0x80).</summary>
    internal static void WriteU64(IBufferWriter<byte> w, ulong v)
    {
        Span<byte> buf = stackalloc byte[10];
        int n = 0;
        while (v >= 0x80)
        {
            buf[n++] = (byte)(0x80 | (v & 0x7f));
            v >>= 7;
        }
        buf[n++] = (byte)v;
        w.Write(buf[..n]);
    }

    /// <summary>Signed varint as encoded by proxmox-backup's catalog_encode_i64.</summary>
    internal static void WriteI64(IBufferWriter<byte> w, long v)
    {
        Span<byte> buf = stackalloc byte[11];
        int n = 0;
        ulong d = v < 0 ? (ulong)(-(v + 1)) + 1 : (ulong)v;
        while (true)
        {
            if (d < 0x80)
            {
                if (v < 0)
                {
                    buf[n++] = (byte)(0x80 | d);
                    buf[n++] = 0;
                }
                else
                {
                    buf[n++] = (byte)d;
                }
                break;
            }
            buf[n++] = (byte)(0x80 | (d & 0x7f));
            d >>= 7;
        }
        w.Write(buf[..n]);
    }
}
