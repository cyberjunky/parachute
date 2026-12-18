using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pbs.Core.Formats;

namespace Pbs.Core.Protocol;

public static class CryptModes
{
    public const string None = "none";
    public const string Encrypt = "encrypt";
}

/// <summary>
/// Signature of the snapshot manifest, as proxmox-backup-client makes it (pbs-datastore, manifest.rs): HMAC-SHA256
/// over the canonical JSON (sorted keys, no spaces) without "signature" and "unprotected". The manifest holds the
/// checksum of each index and an index the digest of each chunk, so this protects the whole snapshot.
/// </summary>
public static class ManifestSignature
{
    private const string FingerprintProperty = "key-fingerprint";

    public static bool IsEncrypted(this ManifestFile file) => file.CryptMode == CryptModes.Encrypt;

    /// <summary>Fingerprint of the key the snapshot was made with; null when it was made without one.</summary>
    public static string? KeyFingerprint(this BackupManifest manifest) =>
        manifest.Unprotected is { ValueKind: JsonValueKind.Object } u && u.TryGetProperty(FingerprintProperty, out var fp)
        && fp.ValueKind == JsonValueKind.String ? fp.GetString()!.ToLowerInvariant() : null;

    public static BackupManifest Sign(this BackupManifest manifest, CryptKey key)
    {
        using var unprotected = JsonDocument.Parse("{\"" + FingerprintProperty + "\":\"" + key.Fingerprint + "\"}");
        return manifest with { Signature = Compute(manifest, key), Unprotected = unprotected.RootElement.Clone() };
    }

    /// <summary>Throws when the manifest was not made with this key or was changed afterwards.</summary>
    public static void VerifySignature(this BackupManifest manifest, CryptKey key)
    {
        if (manifest.KeyFingerprint() is { } fp && fp != key.Fingerprint)
            throw new InvalidDataException($"The snapshot was made with another encryption key ({CryptKey.ShortFingerprint(fp)}).");
        if (manifest.Signature is null)
            throw new InvalidDataException("The snapshot's manifest is not signed, so it may have been changed.");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(manifest.Signature), Encoding.UTF8.GetBytes(Compute(manifest, key))))
            throw new InvalidDataException("The signature of the snapshot's manifest is wrong: it was changed after the backup.");
    }

    /// <summary>Throws when an index is not the one the manifest lists. The official client checks the same.</summary>
    public static void VerifyIndex(this BackupManifest manifest, string archiveName, DynamicIndex index)
    {
        var file = manifest.Files.FirstOrDefault(f => f.Filename == archiveName)
            ?? throw new InvalidDataException($"The snapshot's manifest does not list {archiveName}.");
        if (file.Size != (ulong)index.Size || !string.Equals(file.Csum, index.ChecksumHex(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{archiveName} does not match the snapshot's manifest.");
    }

    private static string Compute(BackupManifest manifest, CryptKey key) =>
        Convert.ToHexStringLower(key.ComputeAuthTag(Encoding.UTF8.GetBytes(Canonical(manifest))));

    internal static string Canonical(BackupManifest m)
    {
        var s = new StringBuilder();
        s.Append("{\"backup-id\":").Append(Quote(m.BackupId));
        s.Append(",\"backup-time\":").Append(m.BackupTime);
        s.Append(",\"backup-type\":").Append(Quote(m.BackupType));
        s.Append(",\"files\":[");
        for (int i = 0; i < m.Files.Count; i++)
        {
            var f = m.Files[i];
            if (i > 0) s.Append(',');
            s.Append("{\"crypt-mode\":").Append(Quote(f.CryptMode ?? CryptModes.None));   // missing in backups made before PBS 0.8
            s.Append(",\"csum\":").Append(Quote(f.Csum.ToLowerInvariant()));
            s.Append(",\"filename\":").Append(Quote(f.Filename));
            s.Append(",\"size\":").Append(f.Size).Append('}');
        }
        return s.Append("]}").ToString();
    }

    /// <summary>A JSON string as Rust's serde_json writes it: only quotes, backslashes and control characters are escaped.</summary>
    private static string Quote(string value)
    {
        var s = new StringBuilder("\"");
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': s.Append("\\\""); break;
                case '\\': s.Append("\\\\"); break;
                case '\b': s.Append("\\b"); break;
                case '\f': s.Append("\\f"); break;
                case '\n': s.Append("\\n"); break;
                case '\r': s.Append("\\r"); break;
                case '\t': s.Append("\\t"); break;
                case < ' ': s.Append("\\u").Append(((int)c).ToString("x4")); break;
                default: s.Append(c); break;
            }
        }
        return s.Append('"').ToString();
    }
}
