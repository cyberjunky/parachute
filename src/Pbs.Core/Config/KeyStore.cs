using System.Security.Cryptography;
using Pbs.Core.Formats;

namespace Pbs.Core.Config;

/// <summary>
/// Encryption keys, protected like the token secrets (DPAPI in the ACL-protected data folder). Keys are kept by
/// fingerprint until the user deletes them, because older snapshots still need them.
/// </summary>
public static class KeyStore
{
    private static readonly byte[] Entropy = "Parachute/encryption-key/v1"u8.ToArray();
    private const string Prefix = "key-", Extension = ".bin";

    private static string PathFor(string fingerprint)
    {
        string hex = fingerprint.Replace(":", "").ToLowerInvariant();
        // The fingerprint can come from a snapshot on the server, and becomes part of a path.
        if (hex.Length != 64 || !hex.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Invalid key fingerprint.");
        return Path.Combine(AppPaths.SecretsDirectory, Prefix + hex + Extension);
    }

    /// <summary>Fingerprints of the stored keys, oldest first.</summary>
    public static List<string> List()
    {
        var dir = new DirectoryInfo(AppPaths.SecretsDirectory);
        if (!dir.Exists) return [];
        return [.. dir.EnumerateFiles(Prefix + "*" + Extension).OrderBy(f => f.CreationTimeUtc)
            .Select(f => Path.GetFileNameWithoutExtension(f.Name)[Prefix.Length..])
            .Where(hex => hex.Length == 64)
            .Select(hex => string.Join(':', hex.Chunk(2).Select(pair => new string(pair))))];
    }

    public static void Save(CryptKey key, DateTimeOffset? created = null)
    {
        AppPaths.EnsureDataDirectory();
        byte[] plain = KeyFile.Write(key, null, created);
        try { AppPaths.WriteAtomic(PathFor(key.Fingerprint), ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>Deletes a key from this computer. Refuses the one that new backups are encrypted with.</summary>
    public static void Delete(string fingerprint, AppSettings settings)
    {
        if (settings.EncryptBackups && settings.EncryptionKey == fingerprint)
            throw new InvalidOperationException("This key is used for new backups. Choose another key or turn encryption off first.");
        File.Delete(PathFor(fingerprint));
    }

    /// <summary>The key with this fingerprint; null when it is not on this computer.</summary>
    public static CryptKey? Load(string fingerprint) => Read(fingerprint, file => KeyFile.Read(file, null));

    /// <summary>A key file for proxmox-backup-client or another computer, protected with the password if there is one.</summary>
    public static byte[] Export(string fingerprint, string? password) =>
        Read(fingerprint, file => KeyFile.Write(KeyFile.Read(file, null), password, KeyFile.Created(file)))
        ?? throw new InvalidOperationException("The encryption key is not on this computer.");

    /// <summary>
    /// The key for new backups, or null when encryption is off. Throws when it is on without a usable key: a backup
    /// must never silently go out unencrypted.
    /// </summary>
    public static CryptKey? ForBackup(AppSettings settings)
    {
        if (!settings.EncryptBackups) return null;
        return (settings.EncryptionKey is { } fp ? Load(fp) : null) ?? throw new InvalidOperationException(
            "Encryption is on, but the encryption key is not on this computer. Import the key file in Settings → Encryption, or turn encryption off");
    }

    private static T? Read<T>(string fingerprint, Func<byte[], T> read) where T : class
    {
        string path = PathFor(fingerprint);
        if (!File.Exists(path)) return null;
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.LocalMachine);
        try { return read(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
