using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Formats;
using Pbs.Core.Protocol;

namespace Pbs.Core.Tests;

/// <summary>Client-side encryption. The expected values come from the tests in the source of proxmox-backup.</summary>
[TestClass]
public sealed class EncryptionTests
{
    private static readonly byte[] CountingKey = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    private static ManifestFile File(string name, byte fill, string mode) => new(name, mode, 200, Convert.ToHexStringLower(Enumerable.Repeat(fill, 32).ToArray()));

    [TestMethod]
    public void Fingerprint_MatchesOfficialClient()
    {
        // pbs-key-config/src/lib.rs, fingerprint_checks
        byte[] expected = [14, 171, 212, 70, 11, 110, 185, 202, 52, 80, 35, 222, 226, 183, 120, 199,
                           144, 229, 74, 22, 131, 185, 101, 156, 10, 87, 174, 25, 144, 144, 21, 155];
        Assert.AreEqual(string.Join(':', expected.Select(b => b.ToString("x2"))), new CryptKey(CountingKey).Fingerprint);
    }

    [TestMethod]
    public void ManifestSignature_MatchesOfficialClient()
    {
        // pbs-datastore/src/manifest.rs, test_manifest_signature
        var key = new CryptKey(SCrypt.Generate("test"u8.ToArray(), [], 65536, 8, 1, 32));
        long time = new DateTimeOffset(2020, 6, 26, 13, 56, 5, TimeSpan.Zero).ToUnixTimeSeconds();
        var manifest = new BackupManifest("host", "elsa", time,
            [File("test1.img.fidx", 1, "encrypt"), File("abc.blob", 2, "none")], null, null).Sign(key);

        Assert.AreEqual("d7b446fb7db081662081d4b40fedd858a1d6307a5aff4ecff7d5bf4fd35679e9", manifest.Signature);
        Assert.AreEqual(key.Fingerprint, manifest.KeyFingerprint());
        manifest.VerifySignature(key);
        Assert.ThrowsExactly<InvalidDataException>(() => (manifest with { BackupId = "anna" }).VerifySignature(key));
        Assert.ThrowsExactly<InvalidDataException>(() => (manifest with { Signature = null }).VerifySignature(key));
        Assert.ThrowsExactly<InvalidDataException>(() => manifest.VerifySignature(new CryptKey(CountingKey)));
    }

    [TestMethod]
    public void DataBlob_EncryptedRoundTrips()
    {
        var key = new CryptKey(CountingKey);
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("proxmox backup ", 10000)));
        var compressed = DataBlob.Encode(text, key: key);
        CollectionAssert.AreEqual(DataBlob.EncryptedCompressedMagic.ToArray(), compressed[..8]);
        Assert.IsLessThan(text.Length / 10, compressed.Length);
        CollectionAssert.AreEqual(text, DataBlob.Decode(compressed, key: key));

        // Around the cipher's block size, where the last partial block is handled separately.
        foreach (int size in new[] { 0, 1, 15, 16, 17, 31, 32, 33, 4095, 100_000 })
        {
            var random = RandomNumberGenerator.GetBytes(size);
            var blob = DataBlob.Encode(random, key: key);
            CollectionAssert.AreEqual(DataBlob.EncryptedMagic.ToArray(), blob[..8]);
            Assert.HasCount(size + DataBlob.EncryptedHeaderSize, blob);
            CollectionAssert.AreEqual(random, DataBlob.Decode(blob, key: key), $"{size} bytes");
        }
        CollectionAssert.AreNotEqual(DataBlob.Encode(text, key: key), compressed, "every blob needs its own IV");
    }

    [TestMethod]
    public void DataBlob_RefusesWrongKeyChangedDataAndMixedModes()
    {
        var key = new CryptKey(CountingKey);
        byte[] data = [1, 2, 3, 4];
        var blob = DataBlob.Encode(data, key: key);
        Assert.ThrowsExactly<CryptographicException>(() => DataBlob.Decode(blob, key: CryptKey.Generate()));
        Assert.ThrowsExactly<InvalidDataException>(() => DataBlob.Decode(blob));
        Assert.ThrowsExactly<InvalidDataException>(() => DataBlob.Decode(DataBlob.Encode(data), key: key));
        blob[DataBlob.HeaderSize] ^= 1;   // the IV is not covered by the CRC, but it is by the tag
        Assert.ThrowsExactly<CryptographicException>(() => DataBlob.Decode(blob, key: key));
    }

    [TestMethod]
    public void KeyFile_RoundTrips()
    {
        var key = CryptKey.Generate();
        var created = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var plain = KeyFile.Write(key, null, created);
        Assert.IsFalse(KeyFile.NeedsPassword(plain));
        Assert.AreEqual(key.Fingerprint, KeyFile.Read(plain, null).Fingerprint);
        Assert.AreEqual(created, KeyFile.Created(plain));

        var locked = KeyFile.Write(key, "pässword", created);
        Assert.IsTrue(KeyFile.NeedsPassword(locked));
        Assert.AreEqual(key.Fingerprint, KeyFile.Read(locked, "pässword").Fingerprint);
        Assert.ThrowsExactly<CryptographicException>(() => KeyFile.Read(locked, "password"));
        Assert.ThrowsExactly<CryptographicException>(() => KeyFile.Read(locked, null));
        Assert.ThrowsExactly<ArgumentException>(() => KeyFile.Write(key, "1234"));
    }

    [TestMethod]
    public void KeyFile_RefusesOtherFiles()
    {
        foreach (string text in new[] { "", "hello", "[]", "{}", """{"kdf":null,"data":"AAAA"}""", """{"kdf":null,"data":5}""", """{"kdf":{"Other":{}},"data":"AAAA"}""" })
            Assert.ThrowsExactly<InvalidDataException>(() => KeyFile.Read(Encoding.UTF8.GetBytes(text), "password"), text);

        string file = Encoding.UTF8.GetString(KeyFile.Write(new CryptKey(CountingKey), null));
        Assert.ThrowsExactly<InvalidDataException>(() => KeyFile.Read(Encoding.UTF8.GetBytes(file.Replace("0e:ab", "00:00")), null));
    }

    [TestMethod]
    public void PreviousSnapshot_IsOnlyReusedWithTheSameKey()
    {
        var key = new CryptKey(CountingKey);
        BackupManifest With(string mode) => new("host", "pc", 1, [File("files.mpxar.didx", 1, mode), File("files.ppxar.didx", 2, mode)], null, null);
        var plain = With("none");
        var encrypted = With("encrypt").Sign(key);

        Assert.IsNull(BackupEngine.WhyNotReusable(plain, null));
        Assert.IsNull(BackupEngine.WhyNotReusable(encrypted, key));
        Assert.IsNotNull(BackupEngine.WhyNotReusable(plain, key));
        Assert.IsNotNull(BackupEngine.WhyNotReusable(encrypted, null));
        Assert.IsNotNull(BackupEngine.WhyNotReusable(encrypted, CryptKey.Generate()));
        Assert.IsNotNull(BackupEngine.WhyNotReusable(encrypted with { BackupTime = 2 }, key));
    }

    [TestMethod]
    public void KeyStore_NeverFallsBackToUnencrypted()
    {
        string folder = Path.Combine(Path.GetTempPath(), "pbs-keys-" + Guid.NewGuid().ToString("N")[..8]);
        AppPaths.UseDataDirectory(folder);
        try
        {
            Directory.CreateDirectory(AppPaths.SecretsDirectory);
            CryptKey key = CryptKey.Generate(), older = CryptKey.Generate();
            var settings = new AppSettings { EncryptBackups = true };
            Assert.ThrowsExactly<InvalidOperationException>(() => KeyStore.ForBackup(settings));
            settings.EncryptionKey = key.Fingerprint;
            Assert.ThrowsExactly<InvalidOperationException>(() => KeyStore.ForBackup(settings));

            KeyStore.Save(older);
            KeyStore.Save(key);
            Assert.AreEqual(key.Fingerprint, KeyStore.ForBackup(settings)!.Fingerprint);
            Assert.AreEqual(older.Fingerprint, KeyStore.Load(older.Fingerprint)!.Fingerprint);
            CollectionAssert.AreEquivalent(new[] { older.Fingerprint, key.Fingerprint }, KeyStore.List());
            Assert.AreEqual(key.Fingerprint, KeyFile.Read(KeyStore.Export(key.Fingerprint, "secret"), "secret").Fingerprint);
            Assert.IsNull(KeyStore.Load(CryptKey.Generate().Fingerprint));
            Assert.ThrowsExactly<InvalidDataException>(() => KeyStore.Load(@"..\..\x"));   // comes from the server

            Assert.ThrowsExactly<InvalidOperationException>(() => KeyStore.Delete(key.Fingerprint, settings));
            KeyStore.Delete(older.Fingerprint, settings);
            Assert.AreEqual(key.Fingerprint, KeyStore.List().Single());

            settings.EncryptBackups = false;
            Assert.IsNull(KeyStore.ForBackup(settings));
            KeyStore.Delete(key.Fingerprint, settings);
            Assert.IsEmpty(KeyStore.List());
        }
        finally { Directory.Delete(folder, true); }
    }
}
