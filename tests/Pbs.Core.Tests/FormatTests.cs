using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Pbs.Core.Formats;

namespace Pbs.Core.Tests;

[TestClass]
public sealed class FormatTests
{
    [TestMethod]
    public void SipHash24_MatchesReferenceVectors()
    {
        // Reference vectors from the SipHash paper (key 00..0f, message 00..len-1).
        const ulong k0 = 0x0706050403020100, k1 = 0x0f0e0d0c0b0a0908;
        Assert.AreEqual(0x726fdb47dd0e0e31UL, SipHash.Hash24(k0, k1, []));
        byte[] msg = [.. Enumerable.Range(0, 15).Select(i => (byte)i)];
        Assert.AreEqual(0xa129ca6149be45e5UL, SipHash.Hash24(k0, k1, msg));
        byte[] msg8 = [.. Enumerable.Range(0, 8).Select(i => (byte)i)];
        Assert.AreEqual(0x93f5f5799a932462UL, SipHash.Hash24(k0, k1, msg8));
    }

    private static List<int> ChunkLengths(byte[] data, int split)
    {
        var chunker = new Chunker();
        var lengths = new List<int>();
        int current = 0;
        for (int pos = 0; pos < data.Length; pos += split)
        {
            ReadOnlySpan<byte> piece = data.AsSpan(pos, Math.Min(split, data.Length - pos));
            while (!piece.IsEmpty)
            {
                int b = chunker.Scan(piece);
                if (b == 0) { current += piece.Length; break; }
                lengths.Add(current + b);
                current = 0;
                piece = piece[b..];
            }
        }
        if (current > 0) lengths.Add(current);
        return lengths;
    }

    private static byte[] RandomData(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    [TestMethod]
    public void Chunker_BoundariesDoNotDependOnWriteSize()
    {
        var data = RandomData(48 * 1024 * 1024, 1);
        var a = ChunkLengths(data, 1 << 20);
        var b = ChunkLengths(data, 4093);
        CollectionAssert.AreEqual(a, b);
        Assert.AreEqual(data.Length, a.Sum());
    }

    [TestMethod]
    public void Chunker_RespectsMinAndMaxSizes()
    {
        var data = RandomData(64 * 1024 * 1024, 2);
        var lengths = ChunkLengths(data, 1 << 20);
        foreach (var l in lengths.SkipLast(1))
        {
            Assert.IsGreaterThanOrEqualTo(1024 * 1024, l);
            Assert.IsLessThanOrEqualTo(16 * 1024 * 1024, l);
        }
        // Zeros never trigger a content boundary: max-size chunks.
        var zeros = ChunkLengths(new byte[40 * 1024 * 1024], 1 << 20);
        Assert.AreEqual(16 * 1024 * 1024, zeros[0]);
    }

    [TestMethod]
    public void Chunker_ResynchronisesAfterAnInsertion()
    {
        var data = RandomData(64 * 1024 * 1024, 3);
        var shifted = new byte[data.Length + 100];
        new Random(9).NextBytes(shifted.AsSpan(0, 100));
        data.CopyTo(shifted, 100);

        static HashSet<string> Digests(byte[] d, List<int> lens)
        {
            var set = new HashSet<string>();
            int pos = 0;
            foreach (var l in lens) { set.Add(Convert.ToHexString(SHA256.HashData(d.AsSpan(pos, l)))); pos += l; }
            return set;
        }
        var original = Digests(data, ChunkLengths(data, 1 << 20));
        var moved = Digests(shifted, ChunkLengths(shifted, 1 << 20));
        int shared = original.Intersect(moved).Count();
        Assert.IsGreaterThanOrEqualTo(original.Count - 2, shared, "content-defined chunking must re-align after an insert");
    }

    [TestMethod]
    public void DataBlob_RoundTrips()
    {
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("proxmox backup ", 10000)));
        var compressed = DataBlob.Encode(text);
        CollectionAssert.AreEqual(DataBlob.CompressedMagic.ToArray(), compressed[..8]);
        Assert.IsLessThan(text.Length / 10, compressed.Length);
        CollectionAssert.AreEqual(text, DataBlob.Decode(compressed));

        var random = RandomData(100_000, 4);
        var raw = DataBlob.Encode(random);
        CollectionAssert.AreEqual(DataBlob.UncompressedMagic.ToArray(), raw[..8]);
        CollectionAssert.AreEqual(random, DataBlob.Decode(raw));

        raw[^1] ^= 0xff;
        Assert.ThrowsExactly<InvalidDataException>(() => DataBlob.Decode(raw));
    }

    [TestMethod]
    public void CatalogVarints_MatchProxmoxEncoding()
    {
        static byte[] U(ulong v) { var w = new ArrayBufferWriter<byte>(); CatalogWriter.WriteU64(w, v); return w.WrittenSpan.ToArray(); }
        static byte[] I(long v) { var w = new ArrayBufferWriter<byte>(); CatalogWriter.WriteI64(w, v); return w.WrittenSpan.ToArray(); }
        CollectionAssert.AreEqual(new byte[] { 0 }, U(0));
        CollectionAssert.AreEqual(new byte[] { 127 }, U(127));
        CollectionAssert.AreEqual(new byte[] { 0x80, 0x01 }, U(128));
        CollectionAssert.AreEqual(new byte[] { 0xAC, 0x02 }, U(300));
        CollectionAssert.AreEqual(U(1_700_000_000), I(1_700_000_000));
        CollectionAssert.AreEqual(new byte[] { 0x81, 0x00 }, I(-1));
    }

    [TestMethod]
    public void DynamicIndex_ParsesAndChecksums()
    {
        var digests = Enumerable.Range(0, 3).Select(i => SHA256.HashData([(byte)i])).ToArray();
        ulong[] ends = [100, 250, 400];
        var file = new byte[DynamicIndex.HeaderSize + 3 * DynamicIndex.EntrySize];
        DynamicIndex.Magic.CopyTo(file);
        for (int i = 0; i < 3; i++)
        {
            BitConverter.TryWriteBytes(file.AsSpan(DynamicIndex.HeaderSize + i * 40), ends[i]);
            digests[i].CopyTo(file, DynamicIndex.HeaderSize + i * 40 + 8);
        }
        var idx = DynamicIndex.Parse(file);
        Assert.AreEqual(3, idx.Count);
        Assert.AreEqual(400, idx.Size);
        Assert.AreEqual(0, idx.FindChunk(0));
        Assert.AreEqual(0, idx.FindChunk(99));
        Assert.AreEqual(1, idx.FindChunk(100));
        Assert.AreEqual(2, idx.FindChunk(399));
        Assert.AreEqual(100, idx.ChunkStart(1));

        using var csum = new DynamicIndexChecksum();
        for (int i = 0; i < 3; i++) csum.Add(ends[i], digests[i]);
        var expected = SHA256.HashData(file.AsSpan(DynamicIndex.HeaderSize));
        Assert.AreEqual(Convert.ToHexStringLower(expected), csum.FinishHex());
    }
}
