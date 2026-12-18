using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Generators;

namespace Pbs.Core.Formats;

/// <summary>
/// Key files of proxmox-backup-client ("key create", --keyfile): JSON with the key as it is, or encrypted with a
/// key derived from a password (scrypt, or PBKDF2 in files made with --kdf pbkdf2).
/// </summary>
public static class KeyFile
{
    /// <summary>The official client refuses shorter passwords.</summary>
    public const int MinPasswordLength = 5;

    private const int ScryptN = 65536, ScryptR = 8, ScryptP = 1;
    private const long MaxScryptMemory = 1025L * 1024 * 1024;   // same limit as the official client
    private const int ProtectedSize = CryptKey.IvSize + CryptKey.TagSize + CryptKey.KeySize;

    public static byte[] Write(CryptKey key, string? password, DateTimeOffset? created = null)
    {
        byte[]? salt = null;
        byte[] data;
        if (string.IsNullOrEmpty(password)) data = key.Raw.ToArray();
        else
        {
            byte[] secret = Encoding.UTF8.GetBytes(password);
            if (secret.Length < MinPasswordLength)
                throw new ArgumentException($"The password needs at least {MinPasswordLength} characters.", nameof(password));
            salt = RandomNumberGenerator.GetBytes(32);
            byte[] derived = SCrypt.Generate(secret, salt, ScryptN, ScryptR, ScryptP, CryptKey.KeySize);
            data = new byte[ProtectedSize];
            CryptKey.Encrypt(derived, key.Raw, data.AsSpan(0, CryptKey.IvSize), data.AsSpan(CryptKey.IvSize, CryptKey.TagSize),
                data.AsSpan(CryptKey.IvSize + CryptKey.TagSize));
            CryptographicOperations.ZeroMemory(derived);
        }

        var now = DateTimeOffset.UtcNow;
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            if (salt is null) json.WriteNull("kdf");
            else
            {
                json.WriteStartObject("kdf");
                json.WriteStartObject("Scrypt");
                json.WriteNumber("n", ScryptN);
                json.WriteNumber("r", ScryptR);
                json.WriteNumber("p", ScryptP);
                json.WriteBase64String("salt", salt);
                json.WriteEndObject();
                json.WriteEndObject();
            }
            json.WriteString("created", Rfc3339(created ?? now));
            json.WriteString("modified", Rfc3339(now));
            json.WriteBase64String("data", data);
            json.WriteString("fingerprint", key.Fingerprint);
            json.WriteEndObject();
        }
        CryptographicOperations.ZeroMemory(data);
        return stream.ToArray();
    }

    private static string Rfc3339(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>True when the file can only be read with a password. Throws when it is not a key file.</summary>
    public static bool NeedsPassword(ReadOnlyMemory<byte> file) => Parse(file, root => Kdf(root) is not null);

    /// <summary>
    /// Reads the key. A wrong password gives a <see cref="CryptographicException"/>, anything else that is wrong
    /// an <see cref="InvalidDataException"/>.
    /// </summary>
    public static CryptKey Read(ReadOnlyMemory<byte> file, string? password) => Parse(file, root =>
    {
        byte[] data = root.GetProperty("data").GetBytesFromBase64();
        if (Kdf(root) is { } kdf)
        {
            if (data.Length != ProtectedSize)
                throw new InvalidDataException($"The key file is damaged: the protected key has {data.Length} bytes instead of {ProtectedSize}.");
            byte[] secret = Encoding.UTF8.GetBytes(password ?? "");
            if (secret.Length < MinPasswordLength) throw new CryptographicException("The password is not correct.");
            byte[] derived = Derive(kdf, secret);
            try
            {
                data = CryptKey.Decrypt(derived, data.AsSpan(CryptKey.IvSize + CryptKey.TagSize),
                    data.AsSpan(0, CryptKey.IvSize), data.AsSpan(CryptKey.IvSize, CryptKey.TagSize));
            }
            catch (CryptographicException ex)
            {
                string? hint = root.TryGetProperty("hint", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                throw new CryptographicException("The password is not correct." + (hint is null ? "" : $" Password hint: {hint}"), ex);
            }
        }
        if (data.Length != CryptKey.KeySize)
            throw new InvalidDataException($"The key file is damaged: the key has {data.Length} bytes instead of {CryptKey.KeySize}.");

        var key = new CryptKey(data);
        CryptographicOperations.ZeroMemory(data);
        if (root.TryGetProperty("fingerprint", out var fp) && fp.ValueKind == JsonValueKind.String
            && !string.Equals(fp.GetString(), key.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The key file is damaged: the key does not match the fingerprint in the file.");
        return key;
    });

    /// <summary>When the key was made, if the file says so.</summary>
    public static DateTimeOffset? Created(ReadOnlyMemory<byte> file) => Parse(file, root =>
        root.TryGetProperty("created", out var c) && c.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(c.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t : (DateTimeOffset?)null);

    private static JsonElement? Kdf(JsonElement root) =>
        root.TryGetProperty("kdf", out var kdf) && kdf.ValueKind != JsonValueKind.Null ? kdf : null;

    private static byte[] Derive(JsonElement kdf, byte[] password)
    {
        if (kdf.TryGetProperty("Scrypt", out var s))
        {
            long n = s.GetProperty("n").GetInt64(), r = s.GetProperty("r").GetInt64(), p = s.GetProperty("p").GetInt64();
            if (n is < 2 or > int.MaxValue || !BitOperations.IsPow2(n) || r is < 1 or > 1024 || p is < 1 or > 64 || 128 * n * r > MaxScryptMemory)
                throw new InvalidDataException("The key file has scrypt settings that are not supported.");
            return SCrypt.Generate(password, s.GetProperty("salt").GetBytesFromBase64(), (int)n, (int)r, (int)p, CryptKey.KeySize);
        }
        if (kdf.TryGetProperty("PBKDF2", out var b))
        {
            int iterations = b.GetProperty("iter").GetInt32();
            if (iterations is < 1 or > 100_000_000) throw new InvalidDataException("The key file has PBKDF2 settings that are not supported.");
            return Rfc2898DeriveBytes.Pbkdf2(password, b.GetProperty("salt").GetBytesFromBase64(), iterations, HashAlgorithmName.SHA256, CryptKey.KeySize);
        }
        throw new InvalidDataException("The key file uses an unknown way to protect the key with a password.");
    }

    private static T Parse<T>(ReadOnlyMemory<byte> file, Func<JsonElement, T> read)
    {
        try
        {
            ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];   // saved again by a text editor
            if (file.Span.StartsWith(bom)) file = file[bom.Length..];
            using var doc = JsonDocument.Parse(file);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("data", out _))
                throw new InvalidDataException("This is not a Proxmox Backup encryption key file.");
            return read(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("This is not a Proxmox Backup encryption key file.", ex);
        }
    }
}
