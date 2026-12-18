using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pbs.Core.Protocol;

public sealed record ApiResponse<T>(T? Data);

public sealed record VersionInfo(string Version, string Release, string? Repoid);

public sealed record DatastoreInfo(string Store, string? Comment);

public sealed record NamespaceInfo(string Ns, string? Comment);

public sealed record DatastoreStatus(long Total, long Used, long Avail);

/// <summary>GET status/datastore-usage. The date (Unix time) is the server's forecast from last month's usage; in the past when usage does not grow.</summary>
public sealed record DatastoreUsage(string Store, long? EstimatedFullDate);

public sealed record BackupGroupInfo(
    string BackupType,
    string BackupId,
    long LastBackup,
    int BackupCount,
    string? Owner,
    string? Comment);

public sealed record SnapshotFileInfo(string Filename, string? CryptMode, long? Size);

public sealed record SnapshotVerification(string State, string? Upid);

public sealed record SnapshotInfo(
    string BackupType,
    string BackupId,
    long BackupTime,
    List<SnapshotFileInfo>? Files,
    long? Size,
    bool? Protected,
    string? Comment,
    string? Owner,
    SnapshotVerification? Verification)
{
    [JsonIgnore]
    public DateTimeOffset Time => DateTimeOffset.FromUnixTimeSeconds(BackupTime);
}

/// <summary>An entry of the server-side catalog listing (what the PBS web UI file browser shows).</summary>
public sealed record CatalogEntry(string Text, string Type, string? Filepath, bool? Leaf, long? Size, long? Mtime);

public sealed record PruneResult(string BackupType, string BackupId, long BackupTime, bool Keep, bool? Protected);

public sealed record CreateIndexRequest(string ArchiveName);

public sealed record AppendIndexRequest(int Wid, List<string> DigestList, List<ulong> OffsetList);

public sealed record CloseIndexRequest(int Wid, ulong ChunkCount, ulong Size, string Csum);

public sealed record ManifestFile(string Filename, string? CryptMode, ulong Size, string Csum);

/// <summary>index.json.blob — the snapshot manifest.</summary>
public sealed record BackupManifest(
    string BackupType,
    string BackupId,
    long BackupTime,
    List<ManifestFile> Files,
    string? Signature,
    JsonElement? Unprotected);

public sealed record PruneRequest(
    string BackupType,
    string BackupId,
    string? Ns,
    bool DryRun,
    int? KeepLast,
    int? KeepHourly,
    int? KeepDaily,
    int? KeepWeekly,
    int? KeepMonthly,
    int? KeepYearly);

public sealed record VerifyRequest(string BackupType, string BackupId, long BackupTime, string? Ns);

/// <summary>GET nodes/{node}/tasks/{upid}/status. <see cref="Exitstatus"/> is "OK" on success.</summary>
public sealed record TaskStatus(string Status, string? Exitstatus)
{
    public bool IsRunning => Status == "running";
}

/// <summary>One line of a server task log.</summary>
public sealed record TaskLogLine(long N, string T);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.KebabCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(ApiResponse<VersionInfo>))]
[JsonSerializable(typeof(ApiResponse<List<DatastoreInfo>>))]
[JsonSerializable(typeof(ApiResponse<List<NamespaceInfo>>))]
[JsonSerializable(typeof(ApiResponse<DatastoreStatus>))]
[JsonSerializable(typeof(ApiResponse<List<DatastoreUsage>>))]
[JsonSerializable(typeof(ApiResponse<List<BackupGroupInfo>>))]
[JsonSerializable(typeof(ApiResponse<List<SnapshotInfo>>))]
[JsonSerializable(typeof(ApiResponse<List<PruneResult>>))]
[JsonSerializable(typeof(ApiResponse<List<CatalogEntry>>))]
[JsonSerializable(typeof(ApiResponse<int>))]
[JsonSerializable(typeof(ApiResponse<string>))]
[JsonSerializable(typeof(ApiResponse<TaskStatus>))]
[JsonSerializable(typeof(ApiResponse<List<TaskLogLine>>))]
[JsonSerializable(typeof(VerifyRequest))]
[JsonSerializable(typeof(ApiResponse<long?>))]
[JsonSerializable(typeof(ApiResponse<JsonElement>))]
[JsonSerializable(typeof(CreateIndexRequest))]
[JsonSerializable(typeof(AppendIndexRequest))]
[JsonSerializable(typeof(CloseIndexRequest))]
[JsonSerializable(typeof(BackupManifest))]
[JsonSerializable(typeof(PruneRequest))]
internal sealed partial class PbsJson : JsonSerializerContext;
