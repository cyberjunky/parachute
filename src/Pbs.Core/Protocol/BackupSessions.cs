using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Pbs.Core.Formats;

namespace Pbs.Core.Protocol;

public static class BackupType
{
    public const string Host = "host";
}

/// <summary>Writer side of the backup protocol (one snapshot per session).</summary>
public sealed class BackupWriterSession : PbsSession
{
    private BackupWriterSession(Stream upgraded, string backupId, long backupTime) : base(upgraded)
    {
        BackupId = backupId;
        BackupTime = backupTime;
    }

    public string BackupId { get; }
    public long BackupTime { get; }

    /// <summary>Starts a new snapshot host/&lt;backupId&gt;/&lt;backupTime&gt;.</summary>
    public static async Task<BackupWriterSession> StartAsync(
        PbsEndpoint ep, string backupId, DateTimeOffset backupTime, CancellationToken ct = default)
    {
        long time = backupTime.ToUnixTimeSeconds();
        string path = "/api2/json/backup" + Query(
            ("backup-type", BackupType.Host),
            ("backup-id", backupId),
            ("backup-time", time.ToString()),
            ("store", ep.Datastore),
            ("ns", ep.Namespace));
        var stream = await UpgradeAsync(ep, path, "proxmox-backup-protocol-v1", ct);
        return new BackupWriterSession(stream, backupId, time);
    }

    public async Task<long?> PreviousBackupTimeAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "previous_backup_time"), ct);
        var r = await response.Content.ReadFromJsonAsync(PbsJson.Default.ApiResponseNullableInt64, ct);
        return r?.Data;
    }

    /// <summary>
    /// Downloads the archive's index from the previous snapshot of this group.
    /// The server registers its chunks as known for this session, so they need not be uploaded again.
    /// Returns null if there is no usable previous snapshot.
    /// </summary>
    public async Task<DynamicIndex?> DownloadPreviousIndexAsync(string archiveName, CancellationToken ct = default)
    {
        try
        {
            using var response = await SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "previous" + Query(("archive-name", archiveName))), ct);
            var data = await response.Content.ReadAsByteArrayAsync(ct);
            return DynamicIndex.HasMagic(data) ? DynamicIndex.Parse(data) : null;
        }
        catch (PbsException ex) when (ex.StatusCode is 400 or 404 or 500)
        {
            // "no valid previous backup" / archive not present in the previous snapshot.
            return null;
        }
    }

    /// <summary>The manifest of the previous snapshot of this group; null if there is no usable previous snapshot.</summary>
    public async Task<BackupManifest?> DownloadPreviousManifestAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await SendAsync(
                new HttpRequestMessage(HttpMethod.Get, "previous" + Query(("archive-name", BackupReaderSession.ManifestName))), ct);
            return BackupReaderSession.ParseManifest(await response.Content.ReadAsByteArrayAsync(ct));
        }
        catch (PbsException ex) when (ex.StatusCode is 400 or 404 or 500) { return null; }
        catch (Exception ex) when (ex is InvalidDataException or JsonException) { return null; }
    }

    public async Task<int> CreateDynamicIndexAsync(string archiveName, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "dynamic_index")
        {
            Content = JsonContent.Create(new CreateIndexRequest(archiveName), PbsJson.Default.CreateIndexRequest),
        };
        using var response = await SendAsync(request, ct);
        var r = await response.Content.ReadFromJsonAsync(PbsJson.Default.ApiResponseInt32, ct);
        return r?.Data ?? throw new PbsException(0, "The server did not return a writer id.");
    }

    public async Task UploadChunkAsync(int wid, ReadOnlyMemory<byte> digest, byte[] encodedBlob, int rawSize, CancellationToken ct = default)
    {
        string path = "dynamic_chunk" + Query(
            ("wid", wid.ToString()),
            ("digest", Convert.ToHexStringLower(digest.Span)),
            ("size", rawSize.ToString()),
            ("encoded-size", encodedBlob.Length.ToString()));
        var content = new ByteArrayContent(encodedBlob);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = content }, ct);
    }

    /// <summary>Appends chunks to an index. <paramref name="startOffsets"/> are the chunk start positions.</summary>
    public async Task AppendDynamicAsync(int wid, List<string> digests, List<ulong> startOffsets, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "dynamic_index")
        {
            Content = JsonContent.Create(new AppendIndexRequest(wid, digests, startOffsets), PbsJson.Default.AppendIndexRequest),
        };
        using var response = await SendAsync(request, ct);
    }

    public async Task CloseDynamicAsync(int wid, ulong chunkCount, ulong size, string csum, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "dynamic_close")
        {
            Content = JsonContent.Create(new CloseIndexRequest(wid, chunkCount, size, csum), PbsJson.Default.CloseIndexRequest),
        };
        using var response = await SendAsync(request, ct);
    }

    public async Task UploadBlobAsync(string fileName, byte[] encodedBlob, CancellationToken ct = default)
    {
        string path = "blob" + Query(("file-name", fileName), ("encoded-size", encodedBlob.Length.ToString()));
        var content = new ByteArrayContent(encodedBlob);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = content }, ct);
    }

    /// <summary>Uploads the manifest, signed when there is a key. The manifest itself is never encrypted: the server reads it.</summary>
    public Task UploadManifestAsync(List<ManifestFile> files, CryptKey? key = null, CancellationToken ct = default)
    {
        using var empty = JsonDocument.Parse("{}");
        var manifest = new BackupManifest(BackupType.Host, BackupId, BackupTime, files, null, empty.RootElement.Clone());
        if (key is not null) manifest = manifest.Sign(key);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(manifest, PbsJson.Default.BackupManifest);
        return UploadBlobAsync(BackupReaderSession.ManifestName, DataBlob.Encode(json, compress: false), ct);
    }

    /// <summary>Commits the snapshot. Dispose the session afterwards to end the server task.</summary>
    public async Task FinishAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, "finish"), ct);
    }
}

/// <summary>Reader side of the backup protocol: download index files and chunks of one snapshot.</summary>
public sealed class BackupReaderSession : PbsSession
{
    internal const string ManifestName = "index.json.blob";

    private BackupReaderSession(Stream upgraded) : base(upgraded) { }

    public static async Task<BackupReaderSession> OpenAsync(
        PbsEndpoint ep, string backupType, string backupId, long backupTime, CancellationToken ct = default)
    {
        string path = "/api2/json/reader" + Query(
            ("backup-type", backupType),
            ("backup-id", backupId),
            ("backup-time", backupTime.ToString()),
            ("store", ep.Datastore),
            ("ns", ep.Namespace));
        var stream = await UpgradeAsync(ep, path, "proxmox-backup-reader-protocol-v1", ct);
        return new BackupReaderSession(stream);
    }

    /// <summary>Downloads a file of the snapshot as stored (index files raw, blobs still encoded).</summary>
    public async Task<byte[]> DownloadAsync(string fileName, CancellationToken ct = default)
    {
        using var response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "download" + Query(("file-name", fileName))), ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<BackupManifest> DownloadManifestAsync(CancellationToken ct = default) =>
        ParseManifest(await DownloadAsync(ManifestName, ct));

    internal static BackupManifest ParseManifest(byte[] blob) =>
        JsonSerializer.Deserialize(DataBlob.Decode(blob), PbsJson.Default.BackupManifest)
            ?? throw new InvalidDataException("Empty snapshot manifest.");

    /// <summary>Downloads an index and checks it against the manifest.</summary>
    public async Task<DynamicIndex> DownloadDynamicIndexAsync(BackupManifest manifest, string archiveName, CancellationToken ct = default)
    {
        var index = DynamicIndex.Parse(await DownloadAsync(archiveName, ct));
        manifest.VerifyIndex(archiveName, index);
        return index;
    }

    /// <summary>Fetches, decodes and verifies one chunk. <paramref name="key"/> is given exactly when the archive is encrypted.</summary>
    public async Task<byte[]> GetChunkAsync(ReadOnlyMemory<byte> digest, CryptKey? key = null, CancellationToken ct = default)
    {
        string hex = Convert.ToHexStringLower(digest.Span);
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "chunk" + Query(("digest", hex))), ct);
        var blob = await response.Content.ReadAsByteArrayAsync(ct);
        var data = DataBlob.Decode(blob, key: key);
        if (!(key?.ComputeDigest(data) ?? SHA256.HashData(data)).AsSpan().SequenceEqual(digest.Span))
            throw new InvalidDataException($"Chunk {hex[..12]} failed its checksum.");
        return data;
    }
}
