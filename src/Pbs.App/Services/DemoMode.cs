#if DEBUG
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Ipc;

namespace Pbs.App.Services;

/// <summary>
/// Development only (Debug builds, <c>--demo &lt;folder&gt; --no-elevate</c>): the app runs on made-up servers,
/// jobs and history in a folder of its own, with a service that "runs" one backup. Used for the screenshots
/// in the README; nothing here talks to a server or the real service.
/// </summary>
public static class DemoMode
{
    private static readonly DateTime Started = DateTime.Now;

    public static void Prepare(string folder)
    {
        // English formatting, whatever this PC uses: the screenshots go into an English README.
        var english = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = english;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = english;
        System.Globalization.CultureInfo.CurrentCulture = english;
        System.Globalization.CultureInfo.CurrentUICulture = english;
        AppPaths.UseDataDirectory(folder);
        Directory.CreateDirectory(AppPaths.LogsDirectory);
        Directory.CreateDirectory(AppPaths.SecretsDirectory);
        if (File.Exists(AppPaths.ConfigFile)) return;

        var home = new ServerConfig { Name = "Backup server", Host = "pbs.example.lan", TokenId = "backup@pbs!desktop",
            Fingerprint = "3f9ac1527e04bd88612cf05ea71943d68b2075cee9310ab4567fc8129de364af" };
        var offsite = new ServerConfig { Name = "Offsite", Host = "pbs.offsite.example", TokenId = "backup@pbs!desktop" };
        var documents = new JobConfig
        {
            Name = "Documents and photos", ServerId = home.Id, Datastore = "home", BackupId = "ana-desktop",
            Sources = [@"C:\Users\Ana\Documents", @"C:\Users\Ana\Pictures", @"C:\Users\Ana\Desktop"],
            Schedule = new ScheduleConfig { Kind = ScheduleKind.Daily, Times = [new(21, 0)] },
            Retention = new RetentionPolicy(KeepLast: 3, KeepDaily: 7, KeepWeekly: 4, KeepMonthly: 6),
        };
        var projects = new JobConfig
        {
            Name = "Projects", ServerId = home.Id, Datastore = "home", BackupId = "ana-desktop",
            Sources = [@"D:\Projects"], Excludes = ["node_modules", "bin", "obj", ".venv"],
            Schedule = new ScheduleConfig { Kind = ScheduleKind.Interval, IntervalMinutes = 480 },
            Retention = new RetentionPolicy(KeepHourly: 24, KeepDaily: 14),
        };
        var system = new JobConfig
        {
            Name = "Whole C: drive", ServerId = offsite.Id, Datastore = "offsite", Namespace = "desktops", BackupId = "ana-desktop",
            Sources = [@"C:\"], VerifyAfterBackup = true,
            Schedule = new ScheduleConfig { Kind = ScheduleKind.Daily, Times = [new(2, 30)], Days = [DayOfWeek.Saturday] },
            Retention = new RetentionPolicy(KeepWeekly: 8, KeepMonthly: 12),
        };
        ConfigStore.Save(new AppConfig { Servers = [home, offsite], Jobs = [documents, projects, system] });
        SecretStore.Save(home.Id, "demo");
        SecretStore.Save(offsite.Id, "demo");

        // Two weeks of history: mostly fine, a warning yesterday and a failure this morning.
        var state = new Dictionary<Guid, JobState>();
        var runs = new List<(JobConfig Job, DateTime Start, TimeSpan Took, long Bytes, RunOutcome Outcome, long Warnings, string? Error, long Files)>();
        var today = DateTime.Today;
        for (int day = 13; day >= 0; day--)
        {
            Add(documents, today.AddDays(-day).AddHours(21), TimeSpan.FromMinutes(3 + day % 4), 2_400_000_000L + day * 9_000_000L,
                day == 1 ? RunOutcome.Warning : RunOutcome.Success, day == 1 ? 2 : 0, null, 48_210 + day * 7);
            for (int slot = 0; slot < 6; slot += 2)
            {
                var start = today.AddDays(-day).AddHours(slot * 4);
                if (start > DateTime.Now.AddHours(-1)) continue;
                bool failed = day == 0 && slot == 2;
                Add(projects, start, TimeSpan.FromSeconds(40 + slot * 11), 860_000_000L, failed ? RunOutcome.Failed : RunOutcome.Success,
                    0, failed ? "The backup server could not be reached: the connection timed out." : null, 12_904);
            }
            if (today.AddDays(-day).DayOfWeek == DayOfWeek.Saturday)
                Add(system, today.AddDays(-day).AddHours(2.5), TimeSpan.FromMinutes(26), 61_000_000_000L, RunOutcome.Success, 14, null, 412_377);
        }
        foreach (var r in runs.OrderBy(r => r.Start)) Write(r.Job, r.Start, r.Took, r.Bytes, r.Outcome, r.Warnings, r.Error, r.Files);
        StateStore.Save(state);

        void Add(JobConfig job, DateTime start, TimeSpan took, long bytes, RunOutcome outcome, long warnings, string? error, long files)
        {
            if (start + took < DateTime.Now) runs.Add((job, start, took, bytes, outcome, warnings, error, files));
        }

        void Write(JobConfig job, DateTime start, TimeSpan took, long bytes, RunOutcome outcome, long warnings, string? error, long files)
        {
            var end = start + took;
            string log = Path.Combine(AppPaths.LogsDirectory, $"{start:yyyyMMdd-HHmmss}-{job.Id:N}.log");
            File.WriteAllText(log, $"{start:yyyy-MM-dd HH:mm:ss} Backup of '{job.Name}' started\n{end:yyyy-MM-dd HH:mm:ss} Finished: {outcome}\n");
            long snapshot = new DateTimeOffset(start).ToUnixTimeSeconds();
            RunHistory.Append(new RunRecord(job.Id, job.Name, "backup", start, end, outcome, error, bytes, bytes / 40, files, warnings,
                outcome == RunOutcome.Failed ? null : snapshot, log));
            var s = state.TryGetValue(job.Id, out var existing) ? existing : state[job.Id] = new JobState();
            s.LastStarted = start; s.LastFinished = end; s.LastOutcome = outcome; s.LastError = error; s.LastLogFile = log;
            if (outcome != RunOutcome.Failed) { s.LastSuccess = end; s.LastSnapshotTime = snapshot; }
        }
    }

    /// <summary>What the service would report: the jobs with their next run, and "Projects" halfway through a backup.</summary>
    public static ServiceStatus Status()
    {
        var config = ConfigStore.Load();
        var state = StateStore.Load();
        var running = config.Jobs.FirstOrDefault(j => j.Schedule.Kind == ScheduleKind.Interval);
        double t = (DateTime.Now - Started).TotalSeconds;
        long total = 18_400_000_000, read = Math.Min(total - 1, (long)(total * (0.42 + t / 900)));
        ActiveRun? active = running is null ? null : new ActiveRun(running.Id, running.Name, DateTime.Now.AddMinutes(-3).AddSeconds(-t),
            new BackupProgress("Backing up files", read, total, read / 30, read - read / 30, read / 34, 812, 4_870, 31_402 + (long)t * 40, 3_311, 0, 0,
                @"D:\Projects\parachute\src\Pbs.Core\Pxar\PxarEncoder.cs", FilesUnchanged: 29_960 + (long)t * 38),
            "Reusing unchanged files from the previous snapshot");
        var jobs = config.Jobs.Select(j => new JobStatus(j.Id, j.Name, j.Enabled, NextRun(j, state.GetValueOrDefault(j.Id)),
            state.GetValueOrDefault(j.Id) ?? new JobState())).ToList();
        return new ServiceStatus("1.1.1", Started.AddHours(-26), active, [], jobs);
    }

    private static DateTime? NextRun(JobConfig job, JobState? state)
    {
        var s = job.Schedule;
        if (s.Kind == ScheduleKind.Interval)
        {
            var next = (state?.LastStarted ?? DateTime.Now).AddMinutes(s.IntervalMinutes);
            while (next < DateTime.Now) next = next.AddMinutes(s.IntervalMinutes);
            return next;
        }
        if (s.Kind != ScheduleKind.Daily) return null;
        for (int day = 0; day < 8; day++)
            foreach (var time in s.Times.Order())
            {
                var at = DateTime.Today.AddDays(day) + time.ToTimeSpan();
                if (at > DateTime.Now && s.Days.Contains(at.DayOfWeek)) return at;
            }
        return null;
    }
}
#endif
