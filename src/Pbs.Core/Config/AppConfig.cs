using System.Text.Json.Serialization;
using Pbs.Core.Backup;
using Pbs.Core.Protocol;

namespace Pbs.Core.Config;

public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public List<ServerConfig> Servers { get; set; } = [];
    public List<JobConfig> Jobs { get; set; } = [];
    public AppSettings Settings { get; set; } = new();

    public ServerConfig? FindServer(Guid id) => Servers.FirstOrDefault(s => s.Id == id);
    public JobConfig? FindJob(Guid id) => Jobs.FirstOrDefault(j => j.Id == id);
}

/// <summary>A Proxmox Backup Server and the API token used to reach it. The secret is stored separately.</summary>
public sealed class ServerConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = PbsEndpoint.DefaultPort;
    /// <summary>user@realm!tokenname</summary>
    public string TokenId { get; set; } = "";
    /// <summary>Pinned SHA-256 certificate fingerprint (hex). Null = rely on Windows certificate trust.</summary>
    public string? Fingerprint { get; set; }

    public PbsEndpoint ToEndpoint(string secret, string datastore, string? ns = null) =>
        new(Host, Port, TokenId, secret, datastore, string.IsNullOrWhiteSpace(ns) ? null : ns, Fingerprint);

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Host : Name;
}

public sealed class JobConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public Guid ServerId { get; set; }
    public string Datastore { get; set; } = "";
    public string? Namespace { get; set; }
    /// <summary>Backup group id on the server (host/&lt;BackupId&gt;). Defaults to the computer name.</summary>
    public string BackupId { get; set; } = Environment.MachineName.ToLowerInvariant();
    public List<string> Sources { get; set; } = [];
    public List<string> Excludes { get; set; } = [];
    public bool UseVss { get; set; } = true;
    public bool UseDefaultExcludes { get; set; } = true;
    /// <summary>Skip reading files unchanged since the previous snapshot (PBS "metadata" change detection).</summary>
    public bool ReuseUnchangedFiles { get; set; } = true;
    /// <summary>Have the server verify the new snapshot after each backup.</summary>
    public bool VerifyAfterBackup { get; set; }
    public ScheduleConfig Schedule { get; set; } = new();
    public RetentionPolicy? Retention { get; set; }

    public JobConfig Clone() => new()
    {
        Id = Id, Name = Name, Enabled = Enabled, ServerId = ServerId, Datastore = Datastore, Namespace = Namespace,
        BackupId = BackupId, Sources = [.. Sources], Excludes = [.. Excludes], UseVss = UseVss,
        UseDefaultExcludes = UseDefaultExcludes, ReuseUnchangedFiles = ReuseUnchangedFiles, VerifyAfterBackup = VerifyAfterBackup,
        Schedule = Schedule.Clone(), Retention = Retention,
    };
}

public sealed class AppSettings
{
    public bool NotifyOnSuccess { get; set; }
    public bool NotifyOnFailure { get; set; } = true;
    /// <summary>Chunk uploads in flight per archive (memory ≈ count × 4–16 MiB).</summary>
    public int UploadConcurrency { get; set; } = 6;
    /// <summary>Upload speed limit in Mbit/s for all backups; 0 = no limit.</summary>
    public int UploadLimitMbps { get; set; }
    /// <summary>New snapshots are encrypted on this computer with the key <see cref="EncryptionKey"/>.</summary>
    public bool EncryptBackups { get; set; }
    /// <summary>Fingerprint of the key for new backups. The key itself is in <see cref="KeyStore"/>.</summary>
    public string? EncryptionKey { get; set; }
    /// <summary>Closing the window keeps the app in the notification area.</summary>
    public bool CloseToNotificationArea { get; set; } = true;
    /// <summary>Days to keep local run logs.</summary>
    public int LogRetentionDays { get; set; } = 90;
    /// <summary>Run logs also get the debug lines: every skipped link, files that are read again, error details.</summary>
    public bool DetailedLogs { get; set; }
    /// <summary>The app looks for a new release on GitHub once a day.</summary>
    public bool CheckForUpdates { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ScheduleKind>))]
public enum ScheduleKind { Manual, Daily, Interval }

public sealed class ScheduleConfig
{
    public ScheduleKind Kind { get; set; } = ScheduleKind.Daily;
    /// <summary>Daily: start times (local).</summary>
    public List<TimeOnly> Times { get; set; } = [new(21, 0)];
    /// <summary>Daily: weekdays it runs on.</summary>
    public List<DayOfWeek> Days { get; set; } = [.. Enum.GetValues<DayOfWeek>()];
    /// <summary>Interval: minutes between runs.</summary>
    public int IntervalMinutes { get; set; } = 240;
    /// <summary>Run as soon as possible when a scheduled time was missed (computer off, service stopped).</summary>
    public bool RunMissed { get; set; } = true;

    public ScheduleConfig Clone() => new()
    {
        Kind = Kind, Times = [.. Times], Days = [.. Days], IntervalMinutes = IntervalMinutes, RunMissed = RunMissed,
    };

    /// <summary>First scheduled time strictly after <paramref name="after"/> (local time), or null for manual jobs.</summary>
    public DateTime? NextAfter(DateTime after, DateTime? lastRun = null)
    {
        switch (Kind)
        {
            case ScheduleKind.Daily when Times.Count > 0 && Days.Count > 0:
                var times = Times.Distinct().Order().ToList();
                for (int d = 0; d <= 7; d++)
                {
                    var day = after.Date.AddDays(d);
                    if (!Days.Contains(day.DayOfWeek)) continue;
                    foreach (var t in times)
                    {
                        var candidate = day + t.ToTimeSpan();
                        if (candidate > after) return candidate;
                    }
                }
                return null;

            case ScheduleKind.Interval when IntervalMinutes > 0:
                var interval = TimeSpan.FromMinutes(Math.Max(5, IntervalMinutes));
                if (lastRun is null) return after.AddMinutes(1);
                var next = lastRun.Value + interval;
                return next > after ? next : after.AddSeconds(1);

            default:
                return null;
        }
    }

    public string Describe()
    {
        switch (Kind)
        {
            case ScheduleKind.Daily:
                string when = string.Join(", ", Times.Order().Select(t => t.ToString("HH:mm")));
                string days = Days.Count == 7 ? "Every day"
                    : Days.Count == 5 && !Days.Contains(DayOfWeek.Saturday) && !Days.Contains(DayOfWeek.Sunday) ? "Weekdays"
                    : string.Join(", ", Days.OrderBy(d => ((int)d + 6) % 7).Select(d => d.ToString()[..3]));
                return $"{days} at {when}";
            case ScheduleKind.Interval:
                return IntervalMinutes % 60 == 0 ? $"Every {IntervalMinutes / 60} hour(s)" : $"Every {IntervalMinutes} minutes";
            default:
                return "Manual only";
        }
    }
}
