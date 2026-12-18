using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace Pbs.Core.Formats;

/// <summary>
/// A client-side encryption key, with the same use of it as proxmox-backup-client (pbs-tools, crypt_config.rs):
/// AES-256-GCM with a random 16-byte IV for data, and an id key derived from it for chunk digests, the manifest
/// signature and the fingerprint. BouncyCastle does the GCM because Windows (and so .NET's AesGcm) only takes 12-byte IVs.
/// </summary>
public sealed class CryptKey
{
    public const int KeySize = 32;
    public const int IvSize = 16;
    public const int TagSize = 16;

    private readonly byte[] _key;
    private readonly byte[] _idKey;

    public CryptKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySize) throw new ArgumentException($"An encryption key has {KeySize} bytes, not {key.Length}.", nameof(key));
        _key = key.ToArray();
        _idKey = Rfc2898DeriveBytes.Pbkdf2(key, "_id_key"u8, 10, HashAlgorithmName.SHA256, 32);
        byte[] digest = ComputeDigest(SHA256.HashData("Proxmox Backup Encryption Key Fingerprint"u8));
        Fingerprint = string.Join(':', digest.Select(b => b.ToString("x2")));
    }

    public static CryptKey Generate() => new(RandomNumberGenerator.GetBytes(KeySize));

    /// <summary>The fingerprint as the official client and the server write it: 32 hex bytes separated by colons.</summary>
    public string Fingerprint { get; }

    /// <summary>The first 8 bytes of a fingerprint, as the PBS web interface shows it.</summary>
    public static string ShortFingerprint(string fingerprint) => fingerprint.Length > 23 ? fingerprint[..23] : fingerprint;

    /// <summary>The raw key, for writing key files.</summary>
    internal ReadOnlySpan<byte> Raw => _key;

    /// <summary>Digest of an encrypted chunk: SHA-256 over the plain data and the id key, so it does not reveal the contents.</summary>
    public byte[] ComputeDigest(ReadOnlySpan<byte> data)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(data);
        sha.AppendData(_idKey);
        return sha.GetHashAndReset();
    }

    /// <summary>HMAC-SHA256 with the id key, used to sign the manifest.</summary>
    public byte[] ComputeAuthTag(ReadOnlySpan<byte> data) => HMACSHA256.HashData(_idKey, data);

    /// <summary>Encrypts into <paramref name="output"/> (same length as the data), with a new random IV.</summary>
    public void Encrypt(ReadOnlySpan<byte> data, Span<byte> iv, Span<byte> tag, Span<byte> output) =>
        Encrypt(_key, data, iv, tag, output);

    /// <summary>Decrypts and authenticates. Throws <see cref="CryptographicException"/> when the key is wrong or the data was changed.</summary>
    public byte[] Decrypt(ReadOnlySpan<byte> data, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> tag) => Decrypt(_key, data, iv, tag);

    internal static void Encrypt(byte[] key, ReadOnlySpan<byte> data, Span<byte> iv, Span<byte> tag, Span<byte> output)
    {
        RandomNumberGenerator.Fill(iv);
        var gcm = Create(true, key, iv);
        int n = gcm.ProcessBytes(data, output);
        Span<byte> rest = stackalloc byte[16 + TagSize];   // the last, partial block and the tag
        int last = gcm.DoFinal(rest);
        rest[..(last - TagSize)].CopyTo(output[n..]);
        rest[(last - TagSize)..last].CopyTo(tag);
    }

    internal static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> tag)
    {
        var gcm = Create(false, key, iv);
        var output = GC.AllocateUninitializedArray<byte>(data.Length);
        int n = gcm.ProcessBytes(data, output);
        n += gcm.ProcessBytes(tag, output.AsSpan(n));
        try { gcm.DoFinal(output.AsSpan(n)); }
        catch (InvalidCipherTextException ex)
        {
            CryptographicOperations.ZeroMemory(output);
            throw new CryptographicException("The data cannot be decrypted: the key is wrong or the data was changed.", ex);
        }
        return output;
    }

    private static GcmBlockCipher Create(bool encrypt, byte[] key, ReadOnlySpan<byte> iv)
    {
        var gcm = new GcmBlockCipher(AesUtilities.CreateEngine());
        gcm.Init(encrypt, new AeadParameters(new KeyParameter(key), TagSize * 8, iv.ToArray()));
        return gcm;
    }
}
