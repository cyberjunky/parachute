using System.Buffers.Binary;

namespace Pbs.Core.Pxar;

/// <summary>pxar archive format constants (format versions 1 and 2).</summary>
public static class PxarFormat
{
    public const ulong FormatVersion = 0x730f6c75df16a40d;
    public const ulong Entry = 0xd5956474e588acef;
    public const ulong EntryV1 = 0x11da850a1c1cceff;
    public const ulong Prelude = 0xe309d79d9f7b771b;
    public const ulong Filename = 0x16701121063917b3;
    public const ulong Symlink = 0x27f971e7dbf5dc5f;
    public const ulong Device = 0x9fc9e906586d5ce9;
    public const ulong XAttr = 0x0dab0229b57dcd03;
    public const ulong AclUser = 0x2ce8540a457d55b8;
    public const ulong AclGroup = 0x136e3eceb04c03ab;
    public const ulong AclGroupObj = 0x10868031e9582876;
    public const ulong AclDefault = 0xbbbb13415a6896f5;
    public const ulong AclDefaultUser = 0xc89357b40532cd1f;
    public const ulong AclDefaultGroup = 0xf90a8a5816038ffe;
    public const ulong FCaps = 0x2da9dd9db5f7fb67;
    public const ulong QuotaProjId = 0xe07540e82f7d1cbb;
    public const ulong Hardlink = 0x51269c8422bd7275;
    public const ulong Payload = 0x28147a1b0b7c1a25;
    public const ulong PayloadRef = 0x419d3d6bc4ba977e;
    public const ulong Goodbye = 0x2fec4fa642d5731d;
    public const ulong PayloadStartMarker = 0x834c68c2194a4ed2;   // first record of a payload (.ppxar) stream
    public const ulong PayloadTailMarker = 0x6c72b78b984c81b5;    // last record of a payload stream
    public const ulong GoodbyeTailMarker = 0xef5eed5b753e1555;

    public const ulong HashKey1 = 0x83ac3f1cfbb450db;
    public const ulong HashKey2 = 0xaa4f1b6879369fbd;

    public const int HeaderSize = 16;
    public const int StatSize = 40;
    public const int StatV1Size = 32;
    public const int GoodbyeItemSize = 24;
    public const int PayloadRefSize = 16;   // offset u64, size u64

    /// <summary>Format version written in front of a split (metadata) archive.</summary>
    public const ulong Version2 = 2;

    // st_mode
    public const ulong ModeTypeMask = 0xF000;   // S_IFMT
    public const ulong ModeDirectory = 0x4000;   // S_IFDIR
    public const ulong ModeRegular = 0x8000;   // S_IFREG
    public const ulong ModeSymlink = 0xA000;   // S_IFLNK
    public const ulong ModeOwnerWrite = 0x80;     // S_IWUSR

    // Entry flags carrying FAT / Windows attributes (pbs-client Flags::WITH_FLAG_*).
    public const ulong FlagHidden = 0x2000;
    public const ulong FlagSystem = 0x4000;
    public const ulong FlagArchive = 0x8000;

    public static ulong HashFilename(ReadOnlySpan<byte> name) =>
        Formats.SipHash.Hash24(HashKey1, HashKey2, name);

    public static void WriteHeader(Span<byte> dst, ulong type, ulong fullSize)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst, type);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..], fullSize);
    }
}

/// <summary>Metadata stored in a pxar ENTRY record.</summary>
public readonly record struct PxarStat(ulong Mode, ulong Flags, uint Uid, uint Gid, long MTimeSeconds, uint MTimeNanos)
{
    public bool IsDirectory => (Mode & PxarFormat.ModeTypeMask) == PxarFormat.ModeDirectory;
    public bool IsRegularFile => (Mode & PxarFormat.ModeTypeMask) == PxarFormat.ModeRegular;
    public bool IsSymlink => (Mode & PxarFormat.ModeTypeMask) == PxarFormat.ModeSymlink;

    public DateTimeOffset MTime =>
        DateTimeOffset.FromUnixTimeSeconds(MTimeSeconds).AddTicks(MTimeNanos / 100);

    /// <summary>
    /// The same metadata, marked so that it never equals that of a file on disk: Windows times are multiples of 100 ns.
    /// The next backup then reads the file again instead of reusing an incomplete copy. The restored time is the same.
    /// </summary>
    public PxarStat AsIncomplete() => this with { MTimeNanos = MTimeNanos / 100 * 100 + 1 };

    public void WriteTo(Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst, Mode);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..], Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[16..], Uid);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[20..], Gid);
        BinaryPrimitives.WriteInt64LittleEndian(dst[24..], MTimeSeconds);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[32..], MTimeNanos);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[36..], 0);
    }

    public static PxarStat Read(ReadOnlySpan<byte> src, bool v1)
    {
        ulong mode = BinaryPrimitives.ReadUInt64LittleEndian(src);
        ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(src[8..]);
        uint uid = BinaryPrimitives.ReadUInt32LittleEndian(src[16..]);
        uint gid = BinaryPrimitives.ReadUInt32LittleEndian(src[20..]);
        if (v1)
        {
            ulong nanos = BinaryPrimitives.ReadUInt64LittleEndian(src[24..]);
            return new PxarStat(mode, flags, uid, gid, (long)(nanos / 1_000_000_000), (uint)(nanos % 1_000_000_000));
        }
        long secs = BinaryPrimitives.ReadInt64LittleEndian(src[24..]);
        uint ns = BinaryPrimitives.ReadUInt32LittleEndian(src[32..]);
        return new PxarStat(mode, flags, uid, gid, secs, ns);
    }

    public static PxarStat FromWindows(bool directory, FileAttributes attributes, DateTime lastWriteUtc)
    {
        ulong mode = directory
            ? PxarFormat.ModeDirectory | 0x1ED  // 0755
            : PxarFormat.ModeRegular | ((attributes & FileAttributes.ReadOnly) != 0 ? 0x124UL : 0x1A4UL);
        ulong flags = 0;
        if ((attributes & FileAttributes.Hidden) != 0) flags |= PxarFormat.FlagHidden;
        if ((attributes & FileAttributes.System) != 0) flags |= PxarFormat.FlagSystem;
        if ((attributes & FileAttributes.Archive) != 0) flags |= PxarFormat.FlagArchive;

        long ticks = lastWriteUtc.Ticks - DateTime.UnixEpoch.Ticks;
        long secs = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long rem);
        if (rem < 0) { secs--; rem += TimeSpan.TicksPerSecond; }
        return new PxarStat(mode, flags, 0, 0, secs, (uint)(rem * 100));
    }
}
