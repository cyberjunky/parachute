using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;

namespace Pbs.Core.Formats;

/// <summary>
/// PBS data blob: 8-byte magic, CRC32 (IEEE, little endian) of the payload, payload.
/// Payload is either raw or a single zstd frame. In an encrypted blob a 16-byte IV and a 16-byte tag come
/// before the payload; the CRC covers the encrypted payload only.
/// </summary>
public static class DataBlob
{
    public const int HeaderSize = 12;
    public const int EncryptedHeaderSize = HeaderSize + CryptKey.IvSize + CryptKey.TagSize;
    /// <summary>zstd level used for chunks: matches proxmox-backup-client (fast, good ratio).</summary>
    public const int CompressionLevel = 1;

    public static ReadOnlySpan<byte> UncompressedMagic => [66, 171, 56, 7, 190, 131, 112, 161];
    public static ReadOnlySpan<byte> CompressedMagic => [49, 185, 88, 66, 111, 182, 163, 127];
    public static ReadOnlySpan<byte> EncryptedMagic => [123, 103, 133, 190, 34, 45, 76, 240];
    public static ReadOnlySpan<byte> EncryptedCompressedMagic => [230, 89, 27, 191, 11, 191, 216, 11];

    /// <summary>Encodes data as a blob, compressing when that makes it smaller and encrypting when there is a key.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> data, bool compress = true, CryptKey? key = null)
    {
        if (compress && data.Length > 0)
        {
            int bound = (int)ZstandardEncoder.GetMaxCompressedLength(data.Length);
            byte[] scratch = ArrayPool<byte>.Shared.Rent(bound);
            try
            {
                if (ZstandardEncoder.TryCompress(data, scratch, out int written, CompressionLevel, 0)
                    && written < data.Length)
                {
                    return key is null
                        ? Build(CompressedMagic, scratch.AsSpan(0, written))
                        : BuildEncrypted(EncryptedCompressedMagic, scratch.AsSpan(0, written), key);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
        return key is null ? Build(UncompressedMagic, data) : BuildEncrypted(EncryptedMagic, data, key);
    }

    private static byte[] BuildEncrypted(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> payload, CryptKey key)
    {
        var blob = GC.AllocateUninitializedArray<byte>(EncryptedHeaderSize + payload.Length);
        magic.CopyTo(blob);
        var encrypted = blob.AsSpan(EncryptedHeaderSize);
        key.Encrypt(payload, blob.AsSpan(HeaderSize, CryptKey.IvSize), blob.AsSpan(HeaderSize + CryptKey.IvSize, CryptKey.TagSize), encrypted);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), Crc32.HashToUInt32(encrypted));
        return blob;
    }

    private static byte[] Build(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> payload)
    {
        var blob = GC.AllocateUninitializedArray<byte>(HeaderSize + payload.Length);
        magic.CopyTo(blob);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), Crc32.HashToUInt32(payload));
        payload.CopyTo(blob.AsSpan(HeaderSize));
        return blob;
    }

    /// <summary>
    /// Decodes a blob and verifies its CRC. <paramref name="maxSize"/> bounds decompression. With a key the blob must
    /// be encrypted, without one it must not be: like the official client, never take one for the other.
    /// </summary>
    public static byte[] Decode(ReadOnlySpan<byte> blob, int maxSize = 64 * 1024 * 1024, CryptKey? key = null)
    {
        if (blob.Length < HeaderSize)
            throw new InvalidDataException($"Blob too short ({blob.Length} bytes).");

        ReadOnlySpan<byte> magic = blob[..8];
        bool encrypted = magic.SequenceEqual(EncryptedMagic) || magic.SequenceEqual(EncryptedCompressedMagic);
        if (encrypted && key is null) throw new InvalidDataException("The data is encrypted, and no key was given.");
        if (!encrypted && key is not null) throw new InvalidDataException("The data is not encrypted, but it should be.");
        int header = encrypted ? EncryptedHeaderSize : HeaderSize;
        if (blob.Length < header) throw new InvalidDataException($"Blob too short ({blob.Length} bytes).");
        ReadOnlySpan<byte> payload = blob[header..];

        uint expected = BinaryPrimitives.ReadUInt32LittleEndian(blob[8..12]);
        uint actual = Crc32.HashToUInt32(payload);
        if (expected != actual)
            throw new InvalidDataException($"Blob CRC mismatch (expected {expected:x8}, got {actual:x8}).");

        if (encrypted)
        {
            byte[] plain = key!.Decrypt(payload, blob.Slice(HeaderSize, CryptKey.IvSize), blob.Slice(HeaderSize + CryptKey.IvSize, CryptKey.TagSize));
            return magic.SequenceEqual(EncryptedCompressedMagic) ? Decompress(plain, maxSize) : plain;
        }

        if (magic.SequenceEqual(UncompressedMagic))
            return payload.ToArray();

        if (magic.SequenceEqual(CompressedMagic))
            return Decompress(payload, maxSize);

        throw new InvalidDataException("Unknown blob magic.");
    }

    private static byte[] Decompress(ReadOnlySpan<byte> frame, int maxSize)
    {
        if (ZstandardDecoder.TryGetMaxDecompressedLength(frame, out long size) && size >= 0 && size <= maxSize)
        {
            var output = GC.AllocateUninitializedArray<byte>((int)size);
            if (ZstandardDecoder.TryDecompress(frame, output, out int written))
                return written == output.Length ? output : output[..written];
        }

        // Frame without a content-size field: stream-decode into a growing buffer.
        using var decoder = new ZstandardDecoder();
        var buffer = new ArrayBufferWriter<byte>(Math.Max(frame.Length * 4, 64 * 1024));
        while (true)
        {
            Span<byte> dst = buffer.GetSpan(256 * 1024);
            OperationStatus status = decoder.Decompress(frame, dst, out int consumed, out int produced);
            buffer.Advance(produced);
            frame = frame[consumed..];
            if (buffer.WrittenCount > maxSize)
                throw new InvalidDataException("Decompressed blob exceeds the size limit.");
            if (status == OperationStatus.Done) break;
            if (status == OperationStatus.InvalidData) throw new InvalidDataException("Corrupt zstd frame.");
            if (status == OperationStatus.NeedMoreData && frame.IsEmpty)
                throw new InvalidDataException("Truncated zstd frame.");
        }
        return buffer.WrittenSpan.ToArray();
    }
}
