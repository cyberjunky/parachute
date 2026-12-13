using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Pbs.Core.Protocol;

/// <summary>Regular (non-upgraded) REST calls against /api2/json.</summary>
public sealed class PbsApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly PbsEndpoint _ep;

    public PbsApiClient(PbsEndpoint endpoint, TimeSpan? timeout = null)
    {
        _ep = endpoint;
        var handler = new SocketsHttpHandler
        {
            SslOptions = PbsTls.ClientOptions(endpoint, http11Only: false),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{endpoint.Authority}/api2/json/"),
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", endpoint.AuthorizationValue);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public PbsEndpoint Endpoint => _ep;

    public Task<VersionInfo> GetVersionAsync(CancellationToken ct = default) =>
        GetAsync("version", PbsJson.Default.ApiResponseVersionInfo, ct);

    public Task<List<DatastoreInfo>> ListDatastoresAsync(CancellationToken ct = default) =>
        GetAsync("admin/datastore", PbsJson.Default.ApiResponseListDatastoreInfo, ct);

    public Task<DatastoreStatus> GetDatastoreStatusAsync(string store, CancellationToken ct = default) =>
        GetAsync($"admin/datastore/{Esc(store)}/status", PbsJson.Default.ApiResponseDatastoreStatus, ct);

    public Task<List<DatastoreUsage>> ListDatastoreUsageAsync(CancellationToken ct = default) =>
        GetAsync("status/datastore-usage", PbsJson.Default.ApiResponseListDatastoreUsage, ct);

    public Task<List<NamespaceInfo>> ListNamespacesAsync(string store, CancellationToken ct = default) =>
        GetAsync($"admin/datastore/{Esc(store)}/namespace", PbsJson.Default.ApiResponseListNamespaceInfo, ct);

    public Task<List<BackupGroupInfo>> ListGroupsAsync(string store, string? ns, CancellationToken ct = default) =>
        GetAsync($"admin/datastore/{Esc(store)}/groups{Query(("ns", ns))}", PbsJson.Default.ApiResponseListBackupGroupInfo, ct);

    public async Task<List<SnapshotInfo>> ListSnapshotsAsync(
        string store, string? ns, string? backupType = null, string? backupId = null, CancellationToken ct = default)
    {
        var list = await GetAsync(
            $"admin/datastore/{Esc(store)}/snapshots{Query(("ns", ns), ("backup-type", backupType), ("backup-id", backupId))}",
            PbsJson.Default.ApiResponseListSnapshotInfo, ct);
        list.Sort((a, b) => b.BackupTime.CompareTo(a.BackupTime));
        return list;
    }

    /// <summary>
    /// Lists a folder from the snapshot's catalog, decoded by the server. <paramref name="path"/> is
    /// "/" for the archives, then "/files.pxar.didx/C/Users/...".
    /// </summary>
    /// For split archives (no catalog), pass <paramref name="archiveName"/> (files.mpxar.didx) and a path inside it.
    public Task<List<CatalogEntry>> ListCatalogAsync(string store, string? ns, string type, string id, long time, string path,
        string? archiveName = null, CancellationToken ct = default) =>
        GetAsync($"admin/datastore/{Esc(store)}/catalog{Query(("ns", ns), ("backup-type", type), ("backup-id", id), ("backup-time", time.ToString()), ("filepath", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(path))), ("archive-name", archiveName))}",
            PbsJson.Default.ApiResponseListCatalogEntry, ct);

    /// <summary>Starts the server's verification of one snapshot; returns the task id (UPID).</summary>
    public async Task<string> StartVerifyAsync(string store, VerifyRequest request, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync($"admin/datastore/{Esc(store)}/verify", request, PbsJson.Default.VerifyRequest, ct);
        return await ReadAsync(response, PbsJson.Default.ApiResponseString, ct);
    }

    public Task<TaskStatus> GetTaskStatusAsync(string upid, CancellationToken ct = default) =>
        GetAsync($"nodes/localhost/tasks/{Esc(upid)}/status", PbsJson.Default.ApiResponseTaskStatus, ct);

    /// <summary>The last <paramref name="lines"/> lines of a task log.</summary>
    public async Task<List<string>> GetTaskLogTailAsync(string upid, int lines, CancellationToken ct = default)
    {
        var all = await GetAsync($"nodes/localhost/tasks/{Esc(upid)}/log?start=0&limit=1000", PbsJson.Default.ApiResponseListTaskLogLine, ct);
        return [.. all.TakeLast(lines).Select(l => l.T)];
    }

    public async Task<List<PruneResult>> PruneAsync(string store, PruneRequest request, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"admin/datastore/{Esc(store)}/prune", request, PbsJson.Default.PruneRequest, ct);
        return await ReadAsync(response, PbsJson.Default.ApiResponseListPruneResult, ct);
    }

    public async Task DeleteSnapshotAsync(string store, string? ns, string type, string id, long time, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync(
            $"admin/datastore/{Esc(store)}/snapshots{Query(("ns", ns), ("backup-type", type), ("backup-id", id), ("backup-time", time.ToString()))}", ct);
        await EnsureSuccessAsync(response, ct);
    }

    private async Task<T> GetAsync<T>(string path, JsonTypeInfo<ApiResponse<T>> info, CancellationToken ct)
    {
        using var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadAsync(response, info, ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<ApiResponse<T>> info, CancellationToken ct)
    {
        await EnsureSuccessAsync(response, ct);
        var body = await response.Content.ReadFromJsonAsync(info, ct);
        return body is { Data: { } data } ? data : throw new PbsException((int)response.StatusCode, "The server returned no data.");
    }

    internal static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string text = await response.Content.ReadAsStringAsync(ct);
        throw new PbsException((int)response.StatusCode, DescribeError((int)response.StatusCode, text, response.ReasonPhrase));
    }

    internal static string DescribeError(int status, string body, string? reason)
    {
        string detail = body.Trim();
        if (detail.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(detail);
                if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    detail = m.GetString()!.Trim();
                else if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Object)
                    detail = string.Join("; ", errs.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
            }
            catch (JsonException) { }
        }
        if (detail.Length > 400) detail = detail[..400] + "…";

        // "backup owner check failed (<who is writing> != <owner>)": the group exists and belongs to someone else.
        var owner = System.Text.RegularExpressions.Regex.Match(detail, @"backup owner check failed \((?<auth>[^ ]+) != (?<owner>[^ )]+)\)");
        if (owner.Success)
            return OwnerMismatchMessage(owner.Groups["auth"].Value, owner.Groups["owner"].Value);

        // The reader protocol also answers 401 for a chunk outside the downloaded indexes; the token is fine then.
        if (status == 401 && detail.StartsWith("download chunk", StringComparison.Ordinal))
            return $"The server refused a chunk of the snapshot ({detail})";

        string prefix = status switch
        {
            401 => "Authentication failed: check the API token ID and secret",
            403 => "Permission denied: the API token lacks the required privileges",
            _ => $"HTTP {status} {reason}".TrimEnd(),
        };
        return string.IsNullOrEmpty(detail) ? prefix : $"{prefix} ({detail})";
    }

    /// <summary>Explains that a backup group belongs to another user or token, and how to fix it.</summary>
    public static string OwnerMismatchMessage(string tokenId, string owner) =>
        $"The backup group on the server belongs to {owner}, but this job signs in as {tokenId}. " +
        "An API token may only add snapshots to groups it owns. In the PBS web interface open the datastore, then Content, " +
        $"select the group (host/<group name>) and use Change Owner to set it to {tokenId}. " +
        "Or give the job a different backup group name.";

    internal static string Esc(string s) => Uri.EscapeDataString(s);

    internal static string Query(params ReadOnlySpan<(string Key, string? Value)> pairs)
    {
        var parts = new List<string>();
        foreach (var (k, v) in pairs)
            if (!string.IsNullOrEmpty(v)) parts.Add($"{k}={Esc(v)}");
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);
    }

    public void Dispose() => _http.Dispose();
}
