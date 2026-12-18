using System.Security.Cryptography;
using Pbs.Core.Backup;
using Pbs.Core.Formats;
using Pbs.Core.Logging;
using Pbs.Core.Protocol;
using Pbs.Core.Restore;

namespace Pbs.Core.Tests;

/// <summary>
/// End-to-end tests against a real Proxmox Backup Server. Skipped unless these environment variables are set:
/// PBS_TEST_HOST, PBS_TEST_TOKEN_ID, PBS_TEST_SECRET, PBS_TEST_DATASTORE
/// and optionally PBS_TEST_PORT, PBS_TEST_NAMESPACE, PBS_TEST_FINGERPRINT.
/// Snapshots are written to the groups host/pbs-client-test and host/pbs-client-test-encrypted and deleted afterwards.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ServerIntegrationTests
{
    private const string BackupId = "pbs-client-test";
    public TestContext TestContext { get; set; } = null!;

    private static PbsEndpoint? Endpoint()
    {
        string? host = Environment.GetEnvironmentVariable("PBS_TEST_HOST");
        string? token = Environment.GetEnvironmentVariable("PBS_TEST_TOKEN_ID");
        string? secret = Environment.GetEnvironmentVariable("PBS_TEST_SECRET");
        string? store = Environment.GetEnvironmentVariable("PBS_TEST_DATASTORE");
        if (host is null || token is null || secret is null || store is null) return null;
        int port = int.TryParse(Environment.GetEnvironmentVariable("PBS_TEST_PORT"), out var p) ? p : PbsEndpoint.DefaultPort;
        return new PbsEndpoint(host, port, token, secret, store,
            Environment.GetEnvironmentVariable("PBS_TEST_NAMESPACE"),
            Environment.GetEnvironmentVariable("PBS_TEST_FINGERPRINT"));
    }

    private PbsEndpoint RequireEndpoint() =>
        Endpoint() ?? throw new AssertInconclusiveException("PBS_TEST_* environment variables not set; skipping server test.");

    private IJobLog Log => new DelegateJobLog((level, msg) => TestContext.WriteLine($"{level}: {msg}"));

    [TestMethod]
    public async Task Api_VersionAndDatastores()
    {
        var ep = RequireEndpoint();
        using var api = new PbsApiClient(ep);
        var version = await api.GetVersionAsync(TestContext.CancellationToken);
        TestContext.WriteLine($"PBS {version.Version}-{version.Release}");
        var stores = await api.ListDatastoresAsync(TestContext.CancellationToken);
        Assert.Contains(s => s.Store == ep.Datastore, stores);
    }

    [TestMethod]
    public async Task Backup_Browse_Restore_RoundTrip()
    {
        var ep = RequireEndpoint();
        var ct = TestContext.CancellationToken;
        string root = Path.Combine(Path.GetTempPath(), "pbs-it-" + Guid.NewGuid().ToString("N")[..8]);
        string source = Path.Combine(root, "source");
        string restore = Path.Combine(root, "restore");
        var created = new List<long>();
        using var api = new PbsApiClient(ep);

        try
        {
            var rnd = new Random(42);
            var expected = new Dictionary<string, byte[]>();
            void Add(string rel, int size)
            {
                var data = new byte[size];
                rnd.NextBytes(data);
                string path = Path.Combine(source, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, data);
                expected[rel] = data;
            }
            Add("small.txt", 10);
            Add("empty.bin", 0);
            Add(@"folder\nested\deep.dat", 300_000);
            Add(@"folder\big.bin", 20 * 1024 * 1024);
            Add(@"ünïcødé\名前.txt", 5000);
            for (int i = 0; i < 200; i++) Add($@"many\f{i:D3}.txt", rnd.Next(0, 3000));
            File.SetAttributes(Path.Combine(source, "small.txt"), FileAttributes.Hidden);

            var request = new BackupRequest(ep, BackupId, [source], [], UseVss: false, UseDefaultExcludes: false);
            long total = expected.Values.Sum(d => (long)d.Length);

            // First backup: everything new.
            var first = await BackupEngine.RunAsync(request, Log, null, ct);
            Assert.AreEqual(RunOutcome.Success, first.Outcome, first.Error);
            created.Add(first.SnapshotTime!.Value);
            Assert.AreEqual(expected.Count, first.Final.Files);
            Assert.AreEqual(total, first.Final.BytesRead);

            // Second backup: nothing changed, so no file is read and (almost) nothing is uploaded.
            await Task.Delay(1100, ct);
            var second = await BackupEngine.RunAsync(request, Log, null, ct);
            Assert.AreEqual(RunOutcome.Success, second.Outcome, second.Error);
            created.Add(second.SnapshotTime!.Value);
            TestContext.WriteLine($"2nd run: read {second.Final.BytesRead:N0} bytes, {second.Final.FilesUnchanged} unchanged files, " +
                                  $"uploaded {second.Final.BytesUploaded:N0} bytes, {second.Final.ChunksNew} new / {second.Final.ChunksReused} reused chunks");
            Assert.AreEqual(expected.Count, second.Final.Files);
            Assert.AreEqual((long)expected.Count, second.Final.FilesUnchanged);
            Assert.AreEqual(0L, second.Final.BytesRead, "unchanged files must not be read");
            // New: the metadata chunk (times of the folders above the source change) and the payload tail marker.
            Assert.IsLessThanOrEqualTo(3L, second.Final.ChunksNew, "unchanged data must be deduplicated");

            // Third backup: one file changed, one added. Verified by the server, with an upload limit.
            await Task.Delay(1100, ct);
            Add(@"many\f100.txt", 4321);
            Add(@"many\zz-new.txt", 777);
            var third = await BackupEngine.RunAsync(request with { VerifyAfterBackup = true, Throttle = UploadThrottle.FromMegabits(200) }, Log, null, ct);
            Assert.AreEqual(RunOutcome.Success, third.Outcome, third.Error);   // a failed verification is a warning
            created.Add(third.SnapshotTime!.Value);
            TestContext.WriteLine($"3rd run: read {third.Final.BytesRead:N0} bytes, {third.Final.FilesUnchanged} unchanged files");
            Assert.AreEqual(expected.Count, third.Final.Files);
            Assert.IsGreaterThanOrEqualTo(4321L + 777, third.Final.BytesRead);
            Assert.IsLessThan(20L * 1024 * 1024, third.Final.BytesRead, "the big unchanged file must not be read again");

            // Snapshot listing: split archive, no catalog (as proxmox-backup-client in metadata mode).
            var snaps = await api.ListSnapshotsAsync(ep.Datastore, ep.Namespace, BackupType.Host, BackupId, ct);
            var info = snaps.First(s => s.BackupTime == third.SnapshotTime);
            Assert.Contains(f => f.Filename == BackupEngine.MetadataArchiveName, info.Files!);
            Assert.Contains(f => f.Filename == BackupEngine.PayloadArchiveName, info.Files!);
            Assert.AreEqual("ok", info.Verification?.State);

            // The server can list the metadata archive (this is what the PBS web UI file browser uses).
            string archivePath = "/" + source[0] + "/" + source[3..].Replace('\\', '/');
            var catalog = await api.ListCatalogAsync(ep.Datastore, ep.Namespace, BackupType.Host, BackupId, third.SnapshotTime!.Value,
                archivePath, BackupEngine.MetadataArchiveName, ct);
            TestContext.WriteLine("Catalog: " + string.Join(", ", catalog.Select(c => $"{c.Text}({c.Type})")));
            CollectionAssert.IsSubsetOf(new[] { "folder", "many", "small.txt", "empty.bin", "ünïcødé" }, catalog.Select(c => c.Text).ToList());
            Assert.AreEqual(10L, catalog.First(c => c.Text == "small.txt").Size);

            // Browse.
            await using var browser = await SnapshotBrowser.OpenAsync(ep, new SnapshotRef(BackupType.Host, BackupId, third.SnapshotTime!.Value), _ => null, ct);
            Assert.AreEqual(BackupEngine.MetadataArchiveName, browser.Archives[0]);
            var reader = await browser.GetReaderAsync(BackupEngine.MetadataArchiveName, ct);
            var sourceEntry = await reader.LookupAsync(archivePath, ct);
            Assert.IsNotNull(sourceEntry, archivePath);
            var listing = await reader.ListAsync(sourceEntry, ct);
            CollectionAssert.IsSubsetOf(new[] { "folder", "many", "small.txt", "empty.bin" }, listing.Select(e => e.Name).ToList());

            // Restore everything to an alternate folder and compare (reused and newly read files alike).
            var result = await RestoreEngine.RunAsync(browser, [new RestoreItem(BackupEngine.MetadataArchiveName, sourceEntry)],
                restore, OverwriteMode.Overwrite, Log, null, ct);
            Assert.AreEqual(RunOutcome.Success, result.Outcome, result.Error);
            foreach (var (rel, data) in expected)
            {
                string path = Path.Combine(restore, "source", rel);
                Assert.IsTrue(File.Exists(path), rel);
                CollectionAssert.AreEqual(SHA256.HashData(data), SHA256.HashData(File.ReadAllBytes(path)), rel);
            }
            Assert.IsTrue(File.GetAttributes(Path.Combine(restore, "source", "small.txt")).HasFlag(FileAttributes.Hidden));
            Assert.AreEqual(
                File.GetLastWriteTimeUtc(Path.Combine(source, @"folder\big.bin")),
                File.GetLastWriteTimeUtc(Path.Combine(restore, "source", @"folder\big.bin")));
        }
        finally
        {
            foreach (var t in created)
            {
                try { await api.DeleteSnapshotAsync(ep.Datastore, ep.Namespace, BackupType.Host, BackupId, t, CancellationToken.None); }
                catch (Exception ex) { TestContext.WriteLine($"cleanup: {ex.Message}"); }
            }
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
            catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Encrypted_Backup_Restore_RoundTrip()
    {
        var ep = RequireEndpoint();
        var ct = TestContext.CancellationToken;
        const string id = BackupId + "-encrypted";
        string root = Path.Combine(Path.GetTempPath(), "pbs-it-" + Guid.NewGuid().ToString("N")[..8]);
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        var random = new byte[6 * 1024 * 1024];
        new Random(7).NextBytes(random);
        File.WriteAllBytes(Path.Combine(source, "random.bin"), random);
        File.WriteAllText(Path.Combine(source, "text.txt"), string.Concat(Enumerable.Repeat("compressible ", 50_000)));

        CryptKey key = CryptKey.Generate(), other = CryptKey.Generate();
        var created = new List<long>();
        using var api = new PbsApiClient(ep);
        async Task<BackupResult> BackUpAsync(CryptKey? with)
        {
            if (created.Count > 0) await Task.Delay(1100, ct);   // one snapshot per second
            var result = await BackupEngine.RunAsync(
                new BackupRequest(ep, id, [source], [], UseVss: false, UseDefaultExcludes: false, VerifyAfterBackup: true, Key: with), Log, null, ct);
            Assert.AreEqual(RunOutcome.Success, result.Outcome, result.Error);
            created.Add(result.SnapshotTime!.Value);
            return result;
        }
        async Task CheckAsync(BackupResult backup, CryptKey? with)
        {
            string target = Path.Combine(root, Guid.NewGuid().ToString("N"));
            await using var browser = await SnapshotBrowser.OpenAsync(ep, new SnapshotRef(BackupType.Host, id, backup.SnapshotTime!.Value),
                fp => fp == with?.Fingerprint ? with : null, ct);
            var reader = await browser.GetReaderAsync(BackupEngine.MetadataArchiveName, ct);
            var entry = await reader.LookupAsync("/" + source[0] + "/" + source[3..].Replace('\\', '/'), ct);
            var result = await RestoreEngine.RunAsync(browser, [new RestoreItem(BackupEngine.MetadataArchiveName, entry!)], target, OverwriteMode.Overwrite, Log, null, ct);
            Assert.AreEqual(RunOutcome.Success, result.Outcome, result.Error);
            foreach (var file in Directory.GetFiles(source))
                CollectionAssert.AreEqual(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(target, "source", Path.GetFileName(file))), file);
        }

        try
        {
            var plain = await BackUpAsync(null);
            var first = await BackUpAsync(key);
            Assert.AreEqual(0L, first.Final.FilesUnchanged, "unencrypted chunks must not end up in an encrypted snapshot");
            Assert.AreEqual(0L, first.Final.ChunksReused);
            var second = await BackUpAsync(key);
            Assert.AreEqual(2L, second.Final.FilesUnchanged, "with the same key, unchanged files are not read again");
            var otherKey = await BackUpAsync(other);
            Assert.AreEqual(0L, otherKey.Final.ChunksReused, "chunks of another key must not be reused");
            var plainAgain = await BackUpAsync(null);
            Assert.AreEqual(0L, plainAgain.Final.FilesUnchanged, "encrypted chunks must not end up in an unencrypted snapshot");

            await CheckAsync(plain, null);
            await CheckAsync(first, key);
            await CheckAsync(second, key);
            await CheckAsync(otherKey, other);
            await CheckAsync(plainAgain, null);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CheckAsync(first, other));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CheckAsync(first, null));

            var info = (await api.ListSnapshotsAsync(ep.Datastore, ep.Namespace, BackupType.Host, id, ct)).First(s => s.BackupTime == second.SnapshotTime);
            Assert.AreEqual("encrypt", info.Files!.First(f => f.Filename == BackupEngine.PayloadArchiveName).CryptMode);
            Assert.AreEqual("ok", info.Verification?.State);
        }
        finally
        {
            foreach (var t in created)
            {
                try { await api.DeleteSnapshotAsync(ep.Datastore, ep.Namespace, BackupType.Host, id, t, CancellationToken.None); }
                catch (Exception ex) { TestContext.WriteLine($"cleanup: {ex.Message}"); }
            }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
