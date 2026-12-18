using System.Text;
using Pbs.Core.Pxar;
using Pbs.Core.Restore;

namespace Pbs.Core.Tests;

internal sealed class MemoryReader(byte[] data) : IRandomReader
{
    public long Length => data.Length;
    public ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        data.AsSpan((int)offset, buffer.Length).CopyTo(buffer.Span);
        return ValueTask.CompletedTask;
    }
}

[TestClass]
public sealed class PxarTests
{
    private static PxarStat Dir => PxarStat.FromWindows(true, FileAttributes.Directory, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc));
    private static PxarStat File(FileAttributes a = FileAttributes.Archive) =>
        PxarStat.FromWindows(false, a, new DateTime(2024, 5, 2, 8, 30, 15, 123, DateTimeKind.Utc));

    private static byte[] BuildArchive(Dictionary<string, byte[]> contents)
    {
        var ms = new MemoryStream();
        var enc = new PxarEncoder(b => ms.Write(b), Dir);
        enc.BeginDirectory("C", Dir);
        enc.BeginDirectory("Users", Dir);
        foreach (var name in contents.Keys.Order(StringComparer.Ordinal))
        {
            var data = contents[name];
            enc.BeginFile(name, File(name.StartsWith('.') ? FileAttributes.Hidden : FileAttributes.Archive), (ulong)data.Length);
            enc.WritePayload(data);
            enc.EndFile();
        }
        enc.BeginDirectory("empty", Dir);
        enc.EndDirectory();
        enc.EndDirectory();
        enc.EndDirectory();
        enc.Finish();
        Assert.AreEqual((ulong)ms.Length, enc.Position);
        return ms.ToArray();
    }

    [TestMethod]
    public async Task EncodedArchive_CanBeBrowsedAndRead()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["a.txt"] = Encoding.UTF8.GetBytes("hello"),
            ["zero.bin"] = [],
            [".hidden"] = [1, 2, 3],
            ["ünïcødé 名前.doc"] = Encoding.UTF8.GetBytes(new string('x', 70_000)),
        };
        for (int i = 0; i < 40; i++) files[$"file{i:D3}.dat"] = BitConverter.GetBytes(i);

        var reader = new PxarReader(new MemoryReader(BuildArchive(files)));
        var root = await reader.GetRootAsync();
        var top = await reader.ListAsync(root);
        Assert.AreEqual("C", top.Single().Name);

        var users = (await reader.ListAsync(top[0])).Single();
        Assert.AreEqual("/C/Users", users.Path);
        var listing = await reader.ListAsync(users);
        Assert.AreEqual(files.Count + 1, listing.Count);
        CollectionAssert.AreEqual(listing.Select(e => e.Name).ToList(), listing.Select(e => e.Name).Order(StringComparer.Ordinal).ToList());

        foreach (var (name, data) in files)
        {
            var entry = await reader.LookupAsync("/C/Users/" + name);
            Assert.IsNotNull(entry, name);
            Assert.AreEqual(PxarKind.File, entry.Kind);
            Assert.AreEqual(data.Length, entry.Size);
            var ms = new MemoryStream();
            await reader.CopyPayloadAsync(entry, ms, null, CancellationToken.None);
            CollectionAssert.AreEqual(data, ms.ToArray(), name);
        }

        var hidden = await reader.LookupAsync("/C/Users/.hidden");
        Assert.AreNotEqual(0UL, hidden!.Stat.Flags & PxarFormat.FlagHidden);
        var doc = await reader.LookupAsync("/C/Users/ünïcødé 名前.doc");
        Assert.AreEqual(new DateTime(2024, 5, 2, 8, 30, 15, 123, DateTimeKind.Utc), doc!.Stat.MTime.UtcDateTime);
        var empty = await reader.LookupAsync("/C/Users/empty");
        Assert.AreEqual(0, (await reader.ListAsync(empty!)).Count);
        Assert.IsNull(await reader.LookupAsync("/C/Users/missing"));
    }

    [TestMethod]
    [DataRow("/C/Users/a.txt", @"a.txt")]        // one file into a folder that does not exist yet
    [DataRow("/C/Users", @"Users\a.txt")]        // a whole folder
    public async Task Restore_IntoANewFolder(string selected, string expectedFile)
    {
        var reader = new PxarReader(new MemoryReader(BuildArchive(new() { ["a.txt"] = Encoding.UTF8.GetBytes("hello"), ["zero.bin"] = [] })));
        string parent = Path.Combine(Path.GetTempPath(), "pbs-restore-" + Guid.NewGuid().ToString("N")[..8]);
        string target = Path.Combine(parent, "Restored here");
        try
        {
            var messages = new List<string>();
            var log = new Pbs.Core.Logging.DelegateJobLog((_, m) => messages.Add(m));
            var item = new RestoreItem("x", (await reader.LookupAsync(selected))!);
            for (int run = 0; run < 2; run++)   // the second one overwrites
            {
                var result = await RestoreEngine.RunAsync((_, _) => Task.FromResult(reader), [item], target, OverwriteMode.Overwrite, log, null, CancellationToken.None);
                Assert.AreEqual(Pbs.Core.Backup.RunOutcome.Success, result.Outcome, string.Join("; ", messages));
                string file = Path.Combine(target, expectedFile);
                Assert.AreEqual("hello", System.IO.File.ReadAllText(file));
                Assert.AreEqual(new DateTime(2024, 5, 2, 8, 30, 15, 123, DateTimeKind.Utc), System.IO.File.GetLastWriteTimeUtc(file));
            }
            Assert.IsEmpty(Directory.GetFiles(parent, "~pbs-restore-*", SearchOption.AllDirectories));
        }
        finally { if (Directory.Exists(parent)) Directory.Delete(parent, true); }
    }

    [TestMethod]
    public void FinalPath_HasNoPrefix()
    {
        string folder = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        using var handle = Pbs.Core.Native.Win32.OpenForAttributes(folder);
        Assert.IsFalse(Pbs.Core.Native.Win32.FinalPath(handle).StartsWith(@"\\?\", StringComparison.Ordinal));
    }

    [TestMethod]
    public void GoodbyeTree_IsSearchable()
    {
        var rnd = new Random(5);
        for (int n = 1; n < 200; n++)
        {
            var hashes = Enumerable.Range(0, n).Select(_ => (ulong)rnd.NextInt64()).Distinct().Order().ToArray();
            var tree = new ulong[hashes.Length];
            GoodbyeTree.Build<ulong>(hashes, tree);
            CollectionAssert.AreEquivalent(hashes, tree);
            foreach (var h in hashes)
            {
                // Standard implicit-BST descent must find every element.
                int i = 0;
                while (i < tree.Length && tree[i] != h) i = h < tree[i] ? 2 * i + 1 : 2 * i + 2;
                Assert.IsLessThan(tree.Length, i, $"n={n}");
            }
        }
    }

    /// <summary>
    /// Split archive (pxar v2): metadata stream with a version record and PAYLOAD_REFs, payload stream
    /// framed by start and tail markers. The second archive reuses the first one's payload records the
    /// way a backup injects reused chunks, and must read back identically.
    /// </summary>
    [TestMethod]
    public async Task SplitArchive_LayoutAndReusedPayloads()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["a.txt"] = Encoding.UTF8.GetBytes("hello"),
            ["b.bin"] = [],
            ["c.dat"] = Encoding.UTF8.GetBytes(new string('y', 5000)),
        };

        // Archive 1: everything written normally.
        var meta1 = new MemoryStream();
        var payload1 = new MemoryStream();
        var enc = new PxarEncoder(b => meta1.Write(b), Dir, b => payload1.Write(b));
        enc.BeginDirectory("docs", Dir);
        foreach (var (name, data) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            enc.BeginFile(name, File(), (ulong)data.Length);
            enc.WritePayload(data);
            enc.EndFile();
        }
        enc.EndDirectory();
        enc.Finish();

        byte[] m1 = meta1.ToArray(), p1 = payload1.ToArray();
        Assert.AreEqual((ulong)m1.Length, enc.Position);
        Assert.AreEqual((ulong)p1.Length, enc.PayloadPosition);
        // Metadata: FORMAT_VERSION (24 bytes, value 2) first. Payload: start marker, PAYLOAD records, tail marker.
        Assert.AreEqual(PxarFormat.FormatVersion, BitConverter.ToUInt64(m1, 0));
        Assert.AreEqual(24UL, BitConverter.ToUInt64(m1, 8));
        Assert.AreEqual(2UL, BitConverter.ToUInt64(m1, 16));
        Assert.AreEqual(PxarFormat.PayloadStartMarker, BitConverter.ToUInt64(p1, 0));
        Assert.AreEqual(16UL, BitConverter.ToUInt64(p1, 8));
        Assert.AreEqual(PxarFormat.Payload, BitConverter.ToUInt64(p1, 16));   // first file at offset 16
        Assert.AreEqual(PxarFormat.PayloadTailMarker, BitConverter.ToUInt64(p1, p1.Length - 16));
        Assert.AreEqual(16UL, BitConverter.ToUInt64(p1, p1.Length - 8));
        Assert.AreEqual(16 + files.Values.Sum(d => 16 + d.Length) + 16, p1.Length);

        var reader1 = new PxarReader(new MemoryReader(m1), new MemoryReader(p1));
        var docs1 = await reader1.LookupAsync("/docs");
        var entries1 = await reader1.ListAsync(docs1!);
        Assert.IsTrue(entries1.All(e => e.InPayloadArchive));
        Assert.AreEqual(16L, entries1[0].PayloadRecordOffset);

        // Archive 2: a new file first, then the old payload records copied as one block (as injected chunks).
        var meta2 = new MemoryStream();
        var payload2 = new MemoryStream();
        var enc2 = new PxarEncoder(b => meta2.Write(b), Dir, b => payload2.Write(b));
        enc2.BeginDirectory("docs", Dir);
        enc2.BeginFile("0-new.txt", File(), 3);
        enc2.WritePayload([7, 8, 9]);
        enc2.EndFile();
        ulong injectedAt = enc2.PayloadPosition;
        long blockStart = entries1[0].PayloadRecordOffset, blockEnd = p1.Length - 16;
        payload2.Write(p1, (int)blockStart, (int)(blockEnd - blockStart));
        enc2.AdvancePayload((ulong)(blockEnd - blockStart));
        foreach (var e in entries1)
            enc2.AddPayloadRef(e.Name, e.Stat, (ulong)e.Size, injectedAt + (ulong)(e.PayloadRecordOffset - blockStart));
        Assert.ThrowsExactly<InvalidOperationException>(() => enc2.AddPayloadRef("z", File(), 0, injectedAt));   // not increasing
        enc2.EndDirectory();
        enc2.Finish();

        var reader2 = new PxarReader(new MemoryReader(meta2.ToArray()), new MemoryReader(payload2.ToArray()));
        foreach (var (name, data) in files.Append(new("0-new.txt", [7, 8, 9])))
        {
            var entry = await reader2.LookupAsync("/docs/" + name);
            Assert.IsNotNull(entry, name);
            var ms = new MemoryStream();
            await reader2.CopyPayloadAsync(entry, ms, null, CancellationToken.None);
            CollectionAssert.AreEqual(data, ms.ToArray(), name);
        }

        // Without the payload archive, contents cannot be read but the tree can.
        var metaOnly = new PxarReader(new MemoryReader(meta2.ToArray()));
        var a = await metaOnly.LookupAsync("/docs/a.txt");
        Assert.AreEqual(5L, a!.Size);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => metaOnly.CopyPayloadAsync(a, Stream.Null, null, CancellationToken.None));
    }

    /// <summary>
    /// In a split archive, proxmox-backup-client adds a file's contents to its size in the goodbye table, although
    /// they are in the payload archive. The sum can point beyond the table, which is no corruption.
    /// </summary>
    [TestMethod]
    public async Task SplitArchive_OfTheOfficialClient()
    {
        var meta = new MemoryStream();
        var payload = new MemoryStream();
        var enc = new PxarEncoder(b => meta.Write(b), Dir, b => payload.Write(b));
        var data = Encoding.UTF8.GetBytes(new string('y', 5000));
        enc.BeginFile("c.dat", File(), (ulong)data.Length);
        enc.WritePayload(data);
        enc.EndFile();
        enc.BeginDirectory("docs", Dir);
        enc.EndDirectory();
        enc.Finish();

        byte[] archive = meta.ToArray();
        PxarReader Read() => new(new MemoryReader(archive), new MemoryReader(payload.ToArray()));
        var entries = await Read().ListAsync(await Read().GetRootAsync());
        int table = FindHeader(archive, PxarFormat.Goodbye, 16 + 3 * PxarFormat.GoodbyeItemSize);
        int SizeField(PxarEntry e) => Enumerable.Range(0, 2).Select(i => table + PxarFormat.HeaderSize + i * PxarFormat.GoodbyeItemSize)
            .Single(item => BitConverter.ToInt64(archive, item + 8) == table - e.Start) + 16;

        var file = entries.Single(e => e.Name == "c.dat");
        BitConverter.TryWriteBytes(archive.AsSpan(SizeField(file)), file.End - file.Start + data.Length);
        var found = await Read().LookupAsync("/c.dat");
        var ms = new MemoryStream();
        await Read().CopyPayloadAsync(found!, ms, null, CancellationToken.None);
        CollectionAssert.AreEqual(data, ms.ToArray());

        // For anything else a size beyond the table is still corruption.
        var docs = entries.Single(e => e.Name == "docs");
        BitConverter.TryWriteBytes(archive.AsSpan(SizeField(docs)), docs.End - docs.Start + 5000);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await Read().ListAsync(await Read().GetRootAsync()));
    }

    [TestMethod]
    public async Task UploadThrottle_HoldsTheRate()
    {
        var throttle = new Pbs.Core.Backup.UploadThrottle(1_000_000);   // 1 MB/s, 1 s burst
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 6; i++) await throttle.WaitAsync(500_000, CancellationToken.None);   // 3 MB
        // The first 1 MB passes at once; the remaining 2 MB take about 2 s.
        Assert.IsGreaterThan(1.7, watch.Elapsed.TotalSeconds);
        Assert.IsLessThan(3.5, watch.Elapsed.TotalSeconds);
        Assert.IsNull(Pbs.Core.Backup.UploadThrottle.FromMegabits(0));
        Assert.AreEqual(12_500_000L, Pbs.Core.Backup.UploadThrottle.FromMegabits(100)!.BytesPerSecond);
    }

    [TestMethod]
    public void Encoder_RejectsWrongPayloadLength()
    {
        var enc = new PxarEncoder(_ => { }, Dir);
        enc.BeginFile("x", File(), 3);
        enc.WritePayload([1, 2]);
        Assert.ThrowsExactly<InvalidOperationException>(enc.EndFile);
        Assert.ThrowsExactly<ArgumentException>(() => new PxarEncoder(_ => { }, Dir).BeginFile("a/b", File(), 0));
    }

    /// <summary>Finds a record header of <paramref name="type"/> with the given size, so a test can corrupt it.</summary>
    private static int FindHeader(byte[] archive, ulong type, ulong size)
    {
        var pattern = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(pattern, type);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(pattern.AsSpan(8), size);
        int at = archive.AsSpan().IndexOf(pattern);
        Assert.IsGreaterThanOrEqualTo(0, at, "record not found");
        return at;
    }

    [TestMethod]
    public async Task CorruptSizes_AreRejectedNotTrusted()
    {
        byte[] good = BuildArchive(new() { ["a.txt"] = Encoding.UTF8.GetBytes("hello") });

        // A payload claiming the whole archive (it used to be accepted, and its size preallocated on restore).
        byte[] bad = (byte[])good.Clone();
        int payload = FindHeader(bad, PxarFormat.Payload, 16 + 5);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bad.AsSpan(payload + 8), (ulong)bad.Length);
        await AssertCorruptAsync(bad);

        // A file name record longer than any real name.
        bad = (byte[])good.Clone();
        int name = FindHeader(bad, PxarFormat.Filename, 16 + 6);   // "a.txt" + NUL
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bad.AsSpan(name + 8), 16 + PxarReader.MaxNameBytes + 1);
        await AssertCorruptAsync(bad);

        // The good archive still reads.
        var reader = new PxarReader(new MemoryReader(good));
        var users = await reader.LookupAsync("/C/Users");
        Assert.AreEqual(5, (await reader.ListAsync(users!)).Single(e => e.Name == "a.txt").Size);

        static async Task AssertCorruptAsync(byte[] archive)
        {
            var reader = new PxarReader(new MemoryReader(archive));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            {
                var pending = new Stack<PxarEntry>([await reader.GetRootAsync()]);
                while (pending.TryPop(out var dir))
                    foreach (var e in await reader.ListAsync(dir))
                        if (e.IsDirectory) pending.Push(e);
            });
        }
    }
}
