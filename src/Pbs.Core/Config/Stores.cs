using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pbs.Core.Backup;

namespace Pbs.Core.Config;

/// <summary>
/// Everything lives under %ProgramData%\Parachute, readable only by SYSTEM and Administrators.
/// The service (LocalSystem) and the elevated app share it.
/// </summary>
public static class AppPaths
{
    private static string? _dataDirectory;

    public static string DataDirectory => _dataDirectory ??= ResolveDataDirectory();

    /// <summary>Development only: the app's demo mode (Debug builds) keeps made-up data in a folder of its own.</summary>
    public static void UseDataDirectory(string path) => _dataDirectory = Path.GetFullPath(path);

    /// <summary>
    /// %ProgramData%\Parachute. Versions before the rename used %ProgramData%\ProxmoxBackupClient: the first
    /// elevated process (service or app) moves that folder, with its ACL, jobs, secrets and history, provided it
    /// passes the same trust check as the data folder itself. If it cannot be moved yet (not elevated, or still in
    /// use), the old folder keeps being used.
    /// </summary>
    private static string ResolveDataDirectory()
    {
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string current = Path.Combine(common, "Parachute");
        string legacy = Path.Combine(common, "ProxmoxBackupClient");
        if (DataFolderSecurity.GetAttributes(current) is not null || !Directory.Exists(legacy)) return current;
        if (DataFolderSecurity.IsPrivileged && !DataFolderSecurity.IsTrusted(legacy, out _)) return current;
        try
        {
            Directory.Move(legacy, current);
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Directory.Exists(current) ? current : legacy;   // another process may have just moved it
        }
    }

    public static string ConfigFile => Path.Combine(DataDirectory, "config.json");
    public static string StateFile => Path.Combine(DataDirectory, "state.json");
    public static string HistoryFile => Path.Combine(DataDirectory, "history.jsonl");
    public static string SecretsDirectory => Path.Combine(DataDirectory, "secrets");
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    public const string ServiceName = "Parachute";
    public const string PipeName = "Parachute.Service";

    /// <summary>Where an untrusted data folder was moved to by <see cref="EnsureDataDirectory"/>, for the log.</summary>
    public static string? MovedAside { get; private set; }

    /// <summary>
    /// Creates the data folder with a protected ACL (SYSTEM + Administrators only). In a privileged process an
    /// existing folder must pass <see cref="DataFolderSecurity.IsTrusted"/>; otherwise it is renamed aside (kept for
    /// inspection, never read) and a fresh one is created. Throws when that is not possible.
    /// </summary>
    public static void EnsureDataDirectory()
    {
        string root = DataDirectory;
        if (!DataFolderSecurity.IsPrivileged)
        {
            // Without elevation nothing here can be read anyway, and nothing gains privileges from it.
            Directory.CreateDirectory(root);
            return;
        }

        if (DataFolderSecurity.GetAttributes(root) is { } attrs && !DataFolderSecurity.IsTrusted(root, out string reason))
        {
            string aside = $"{root}.untrusted-{DateTime.Now:yyyyMMdd-HHmmss}";
            try
            {
                if ((attrs & FileAttributes.Directory) != 0) Directory.Move(root, aside);   // moves a link itself, not its target
                else File.Move(root, aside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UnauthorizedAccessException(
                    $"{root} cannot be used because {reason}, and it could not be moved aside: {ex.Message}", ex);
            }
            MovedAside = $"{root} was not used because {reason}; it was renamed to {aside}.";
        }

        var dir = new DirectoryInfo(root);
        if (DataFolderSecurity.GetAttributes(root) is null) dir.Create(DataFolderSecurity.ProtectedAcl());
        else dir.SetAccessControl(DataFolderSecurity.ProtectedAcl());

        // Someone could have created the folder between the check and Create (which then succeeds silently).
        if (!DataFolderSecurity.IsTrusted(root, out string after))
            throw new UnauthorizedAccessException($"{root} cannot be used because {after}.");
        DataFolderSecurity.ResetChildAcls(dir, readableFolder: LogsDirectory);

        foreach (string sub in new[] { SecretsDirectory, LogsDirectory })
        {
            Directory.CreateDirectory(sub);
            if (DataFolderSecurity.GetAttributes(sub) is { } a && (a & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException($"{sub} is a link; refusing to use it.");
        }
    }

    internal static void WriteAtomic(string path, ReadOnlySpan<byte> data)
    {
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            fs.Write(data);
        File.Move(tmp, path, overwrite: true);
    }
}

public static class ConfigStore
{
    public static AppConfig Load()
    {
        try
        {
            if (!File.Exists(AppPaths.ConfigFile)) return new AppConfig();
            using var fs = new FileStream(AppPaths.ConfigFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(fs, CoreJson.Default.AppConfig) ?? new AppConfig();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The configuration file is damaged: {ex.Message}", ex);
        }
    }

    public static void Save(AppConfig config)
    {
        AppPaths.EnsureDataDirectory();
        AppPaths.WriteAtomic(AppPaths.ConfigFile, JsonSerializer.SerializeToUtf8Bytes(config, CoreJson.Default.AppConfig));
    }
}

/// <summary>
/// API token secrets, encrypted with DPAPI (machine scope, so the LocalSystem service can read them)
/// and stored in the ACL-protected data folder.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Entropy = "ProxmoxBackupClient/token-secret/v1"u8.ToArray();

    private static string PathFor(Guid serverId) => Path.Combine(AppPaths.SecretsDirectory, $"{serverId:N}.bin");

    public static void Save(Guid serverId, string secret)
    {
        AppPaths.EnsureDataDirectory();
        byte[] sealedData = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.LocalMachine);
        AppPaths.WriteAtomic(PathFor(serverId), sealedData);
    }

    public static string? Load(Guid serverId)
    {
        string path = PathFor(serverId);
        if (!File.Exists(path)) return null;
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.LocalMachine);
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static bool Exists(Guid serverId) => File.Exists(PathFor(serverId));

    public static void Delete(Guid serverId)
    {
        try { File.Delete(PathFor(serverId)); } catch (IOException) { }
    }

    /// <summary>Resolves a job to a ready-to-use endpoint.</summary>
    public static Protocol.PbsEndpoint Endpoint(AppConfig config, JobConfig job)
    {
        var server = config.FindServer(job.ServerId) ?? throw new InvalidOperationException($"Job '{job.Name}' refers to a server that no longer exists.");
        string secret = Load(server.Id) ?? throw new InvalidOperationException($"No API token secret is stored for server '{server.DisplayName}'.");
        return server.ToEndpoint(secret, job.Datastore, job.Namespace);
    }
}

/// <summary>Runtime state per job, written by the service.</summary>
public sealed class JobState
{
    public DateTime? LastStarted { get; set; }
    public DateTime? LastFinished { get; set; }
    public RunOutcome? LastOutcome { get; set; }
    public string? LastError { get; set; }
    public long? LastSnapshotTime { get; set; }
    public string? LastLogFile { get; set; }
    public DateTime? LastSuccess { get; set; }
    /// <summary>The scheduled slot most recently handled (run or deliberately skipped).</summary>
    public DateTime? LastScheduledSlot { get; set; }
    /// <summary>Speed of the last verification in bytes per second; estimates the progress of the next one.</summary>
    public double? VerifyRate { get; set; }
    /// <summary>Free space on the server as of the last check; null when the server did not tell.</summary>
    public StorageSpace? Storage { get; set; }
}

public static class StateStore
{
    private static readonly Lock Gate = new();

    public static Dictionary<Guid, JobState> Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(AppPaths.StateFile)) return [];
                return JsonSerializer.Deserialize(File.ReadAllBytes(AppPaths.StateFile), CoreJson.Default.DictionaryGuidJobState) ?? [];
            }
            catch (Exception ex) when (ex is JsonException or IOException) { return []; }
        }
    }

    public static void Save(Dictionary<Guid, JobState> state)
    {
        lock (Gate)
        {
            AppPaths.EnsureDataDirectory();
            AppPaths.WriteAtomic(AppPaths.StateFile, JsonSerializer.SerializeToUtf8Bytes(state, CoreJson.Default.DictionaryGuidJobState));
        }
    }
}

/// <summary>One finished run, appended to history.jsonl.</summary>
public static class RunKinds
{
    public const string Backup = "Backup";
    public const string Restore = "Restore";

    /// <summary>Restores are listed in Activity as one "job" of their own.</summary>
    public static readonly Guid RestoreJobId = new("5e57a7e0-0000-4000-8000-00000000a11d");
}

public sealed record RunRecord(
    Guid JobId,
    string JobName,
    string Kind,
    DateTime Started,
    DateTime Finished,
    RunOutcome Outcome,
    string? Error,
    long BytesRead,
    long BytesUploaded,
    long Files,
    long Warnings,
    long? SnapshotTime,
    string? LogFile);

/// <summary>
/// Run history: one JSON line per run in history.jsonl. The service appends, the app reads and clears;
/// they are separate processes, so every access opens the file in a way that excludes a concurrent
/// rewrite and retries briefly when the other side holds it.
/// </summary>
public static class RunHistory
{
    private static readonly Lock Gate = new();

    public static void Append(RunRecord record) => Append(AppPaths.HistoryFile, record);

    /// <summary>Most recent first.</summary>
    public static List<RunRecord> Read(int max = 500) => Read(AppPaths.HistoryFile, max);

    /// <summary>
    /// Removes the runs matching <paramref name="remove"/> and deletes their log files.
    /// Returns the number of runs removed.
    /// </summary>
    public static int Remove(Func<RunRecord, bool> remove) => Remove(AppPaths.HistoryFile, AppPaths.LogsDirectory, remove);

    /// <summary>
    /// Removes runs that finished more than <paramref name="days"/> days ago, their logs, and any other
    /// log file older than that. Called by the service after each run.
    /// </summary>
    public static int ApplyRetention(int days) => ApplyRetention(AppPaths.HistoryFile, AppPaths.LogsDirectory, days, DateTime.Now);

    public static void Append(string historyFile, RunRecord record)
    {
        string line = JsonSerializer.Serialize(record, HistoryJson.Default.RunRecord) + "\n";
        byte[] bytes = new UTF8Encoding(false).GetBytes(line);
        lock (Gate)
        {
            if (Path.GetDirectoryName(historyFile) == AppPaths.DataDirectory) AppPaths.EnsureDataDirectory();
            WithRetry(() =>
            {
                using var fs = new FileStream(historyFile, FileMode.Append, FileAccess.Write, FileShare.Read);
                fs.Write(bytes);
            });
        }
    }

    public static List<RunRecord> Read(string historyFile, int max = 500)
    {
        lock (Gate)
        {
            if (!File.Exists(historyFile)) return [];
            var lines = WithRetry(() => ReadLines(historyFile));
            var result = new List<RunRecord>();
            for (int i = lines.Count - 1; i >= 0 && result.Count < max; i--)
                if (Parse(lines[i]) is { } r) result.Add(r);
            return result;
        }
    }

    public static int Remove(string historyFile, string logsDirectory, Func<RunRecord, bool> remove)
    {
        List<RunRecord> removed = [];
        lock (Gate)
        {
            if (!File.Exists(historyFile)) return 0;
            WithRetry(() =>
            {
                removed = [];
                // FileShare.None: the service cannot append half-way through the rewrite.
                using var fs = new FileStream(historyFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var keep = new StringBuilder();
                using (var reader = new StreamReader(fs, new UTF8Encoding(false), false, 4096, leaveOpen: true))
                {
                    while (reader.ReadLine() is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        if (Parse(line) is { } r && remove(r)) removed.Add(r);
                        else keep.Append(line).Append('\n');   // unreadable lines are kept, not lost
                    }
                }
                if (removed.Count == 0) return;
                fs.SetLength(0);
                fs.Write(new UTF8Encoding(false).GetBytes(keep.ToString()));
            });
        }
        foreach (var r in removed) DeleteLog(r.LogFile, logsDirectory);
        DeleteEmptyFolders(logsDirectory);
        return removed.Count;
    }

    public static int ApplyRetention(string historyFile, string logsDirectory, int days, DateTime now)
    {
        if (days <= 0) return 0;
        var cutoff = now.AddDays(-days);
        int removed = Remove(historyFile, logsDirectory, r => r.Finished < cutoff);
        if (Directory.Exists(logsDirectory))
        {
            foreach (var log in Directory.EnumerateFiles(logsDirectory, "*.log", SearchOption.AllDirectories))
            {
                try { if (File.GetLastWriteTime(log) < cutoff) File.Delete(log); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            DeleteEmptyFolders(logsDirectory);
        }
        return removed;
    }

    private static RunRecord? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var record = JsonSerializer.Deserialize(line, HistoryJson.Default.RunRecord);
            // Runs from before the rename point at %ProgramData%\ProxmoxBackupClient, which has moved.
            const string legacy = @"\ProxmoxBackupClient\logs\";
            if (record?.LogFile is { } log && log.IndexOf(legacy, StringComparison.OrdinalIgnoreCase) is var at and >= 0)
                record = record with { LogFile = Path.Combine(AppPaths.LogsDirectory, log[(at + legacy.Length)..]) };
            return record;
        }
        catch (JsonException) { return null; }
    }

    private static List<string> ReadLines(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, new UTF8Encoding(false));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    /// <summary>Deletes a run's log, but only inside the logs folder (the path comes from a data file).</summary>
    private static void DeleteLog(string? logFile, string logsDirectory)
    {
        if (string.IsNullOrEmpty(logFile)) return;
        try
        {
            string full = Path.GetFullPath(logFile);
            string root = Path.GetFullPath(logsDirectory).TrimEnd('\\') + "\\";
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full)) File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    private static void DeleteEmptyFolders(string logsDirectory)
    {
        if (!Directory.Exists(logsDirectory)) return;
        foreach (var dir in Directory.EnumerateDirectories(logsDirectory))
        {
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void WithRetry(Action action) => WithRetry(() => { action(); return 0; });

    /// <summary>Retries while the other process holds the file (sharing violation), for up to about 2 s.</summary>
    private static T WithRetry<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (IOException ex) when (attempt < 40 && (ex.HResult & 0xFFFF) is 32 or 33)   // sharing / lock violation
            {
                Thread.Sleep(50);
            }
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(Dictionary<Guid, JobState>))]
[JsonSerializable(typeof(Updates.UpdateState))]
public sealed partial class CoreJson : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(RunRecord))]
internal sealed partial class HistoryJson : JsonSerializerContext;
