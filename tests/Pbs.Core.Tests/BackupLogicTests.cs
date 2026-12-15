using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Restore;

namespace Pbs.Core.Tests;

[TestClass]
public sealed class BackupLogicTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void ExcludeFilter_NameAndPathPatterns()
    {
        var f = new ExcludeFilter([@"*.tmp", "node_modules", @"C:\Data\Cache\*", @"\Projects\**\bin"], includeDefaults: true, includeFilesNotToBackup: false);
        Assert.IsTrue(f.IsExcluded(@"C:\x\a.TMP", "a.TMP"));
        Assert.IsTrue(f.IsExcluded(@"D:\src\node_modules", "node_modules"));
        Assert.IsTrue(f.IsExcluded(@"C:\Data\Cache\big.bin", "big.bin"));
        Assert.IsFalse(f.IsExcluded(@"C:\Data\Cache", "Cache"));
        Assert.IsTrue(f.IsExcluded(@"E:\Projects\app\src\bin", "bin"));
        Assert.IsFalse(f.IsExcluded(@"E:\Other\bin", "bin"));
        Assert.IsTrue(f.IsExcluded(@"C:\pagefile.sys", "pagefile.sys"));
        Assert.IsTrue(f.IsExcluded(@"C:\Users\ana\AppData\Local\Temp", "Temp"));
        Assert.IsFalse(f.IsExcluded(@"C:\Users\ana\Documents\report.docx", "report.docx"));
    }

    [TestMethod]
    public void SuggestedExcludes_MatchProfileToolFoldersOnly()
    {
        var f = new ExcludeFilter(ExcludeFilter.SuggestedPatterns, includeDefaults: false, includeFilesNotToBackup: false);
        Assert.IsTrue(f.IsExcluded(@"C:\Users\ana\.claude", ".claude"));
        Assert.IsTrue(f.IsExcluded(@"D:\Users\ana\.copilot", ".copilot"));
        Assert.IsTrue(f.IsExcluded(@"C:\Users\ana\.nuget\packages", "packages"));
        Assert.IsTrue(f.IsExcluded(@"C:\Users\ana\.vscode\extensions", "extensions"));
        Assert.IsTrue(f.IsExcluded(@"C:\dev\app\node_modules", "node_modules"));
        // Settings and keys in the profile stay, and so do project folders with the same names.
        Assert.IsFalse(f.IsExcluded(@"C:\Users\ana\.ssh", ".ssh"));
        Assert.IsFalse(f.IsExcluded(@"C:\Users\ana\.config", ".config"));
        Assert.IsFalse(f.IsExcluded(@"C:\Users\ana\.nuget\NuGet.Config", "NuGet.Config"));
        Assert.IsFalse(f.IsExcluded(@"C:\Users\ana\.vscode\argv.json", "argv.json"));
        Assert.IsFalse(f.IsExcluded(@"C:\dev\app\.vscode", ".vscode"));
        Assert.IsFalse(f.IsExcluded(@"C:\dev\app\.claude", ".claude"));
    }

    [TestMethod]
    public void SuggestedExcludes_MergeKeepsUserLinesAndAddsOnlyMissing()
    {
        string[] mine = ["*.iso", @"\Users\*\.claude"];
        var merged = ExcludeFilter.MergeSuggested(mine, out int added);
        Assert.AreEqual("*.iso", merged[0]);
        Assert.AreEqual(1, merged.Count(l => l.Equals(@"\Users\*\.claude", StringComparison.OrdinalIgnoreCase)));
        int patterns = ExcludeFilter.SuggestedPatterns.Count(l => !l.StartsWith('#'));
        Assert.AreEqual(patterns - 1, added);

        ExcludeFilter.MergeSuggested(merged, out int again);
        Assert.AreEqual(0, again);
    }

    [TestMethod]
    public void FilesNotToBackup_EntriesAreUnderstood()
    {
        var page = FilesNotToBackup.TryParse(@"\Pagefile.sys")!;
        Assert.IsTrue(page.IsMatch(@"D:\pagefile.sys"));
        var ost = FilesNotToBackup.TryParse(@"$UserProfile$\AppData\Local\Microsoft\Outlook\*.ost")!;
        Assert.IsTrue(ost.IsMatch(@"C:\Users\bob\AppData\Local\Microsoft\Outlook\mail.ost"));
        Assert.IsFalse(ost.IsMatch(@"C:\Users\bob\AppData\Local\Microsoft\Outlook\mail.pst"));
        var tree = FilesNotToBackup.TryParse(@"C:\Windows\Temp\* /s")!;
        Assert.IsTrue(tree.IsMatch(@"C:\Windows\Temp\x.log"));
        Assert.IsFalse(tree.IsMatch(@"C:\Windows\Temp"));
        var deep = FilesNotToBackup.TryParse(@"C:\Logs\*.etl /s")!;
        Assert.IsTrue(deep.IsMatch(@"C:\Logs\a\b\trace.etl"));
        Assert.IsTrue(deep.IsMatch(@"C:\Logs\trace.etl"));
        Assert.IsNull(FilesNotToBackup.TryParse(@"%NOT_A_REAL_VARIABLE_42%\x"));
    }

    [TestMethod]
    public void SourceTree_MergesOverlappingSources()
    {
        var t = SourceTree.Build([@"C:\Users\ana\Documents", @"c:\users\ana\Documents\Sub", @"D:\", @"C:\Data"]);
        CollectionAssert.AreEquivalent(new[] { @"C:\Users\ana\Documents", @"D:\", @"C:\Data" }, t.IncludedPaths().ToList());
        CollectionAssert.AreEquivalent(new[] { @"C:\", @"D:\" }, t.Volumes().ToList());
        Assert.ThrowsExactly<NotSupportedException>(() => SourceTree.Build([@"\\server\share"]));
    }

    [TestMethod]
    public void Schedule_DailyAndInterval()
    {
        var s = new ScheduleConfig { Kind = ScheduleKind.Daily, Times = [new(2, 0), new(14, 30)], Days = [DayOfWeek.Monday, DayOfWeek.Wednesday] };
        var monday = new DateTime(2026, 12, 7, 10, 0, 0);    // a Monday
        Assert.AreEqual(new DateTime(2026, 12, 7, 14, 30, 0), s.NextAfter(monday));
        Assert.AreEqual(new DateTime(2026, 12, 9, 2, 0, 0), s.NextAfter(new DateTime(2026, 12, 7, 14, 30, 0)));
        Assert.AreEqual("Mon, Wed at 02:00, 14:30", s.Describe());

        var i = new ScheduleConfig { Kind = ScheduleKind.Interval, IntervalMinutes = 60 };
        Assert.AreEqual(monday.AddHours(1), i.NextAfter(monday, lastRun: monday));
        Assert.IsNull(new ScheduleConfig { Kind = ScheduleKind.Manual }.NextAfter(monday));
    }

    [TestMethod]
    public void Restore_PathMapping()
    {
        Assert.AreEqual(@"C:\Users\ana\file.txt", RestoreEngine.OriginalLocation("/C/Users/ana/file.txt"));
        Assert.IsNull(RestoreEngine.OriginalLocation("/etc/passwd"));
        Assert.AreEqual("a_b_", RestoreEngine.SafeName("a:b?"));
        Assert.AreEqual("_CON.txt", RestoreEngine.SafeName("CON.txt"));
        Assert.AreEqual("trail_", RestoreEngine.SafeName("trail."));
    }

    [TestMethod]
    public void RunHistory_RemoveAndRetention_KeepOthersAndDeleteOnlyTheirLogs()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pbs-hist-" + Guid.NewGuid().ToString("N")[..8]);
        string logs = Path.Combine(dir, "logs");
        string history = Path.Combine(dir, "history.jsonl");
        Directory.CreateDirectory(Path.Combine(logs, "2026-01"));
        Directory.CreateDirectory(Path.Combine(logs, "2026-12"));
        string outside = Path.Combine(dir, "outside.log");
        File.WriteAllText(outside, "must survive");
        try
        {
            var now = new DateTime(2026, 12, 5, 12, 0, 0);
            Guid a = Guid.NewGuid(), b = Guid.NewGuid();
            RunRecord Run(Guid job, DateTime finished, string? log)
            {
                if (log is not null && log.StartsWith(logs)) File.WriteAllText(log, "log");
                return new RunRecord(job, "job", "Backup", finished.AddMinutes(-5), finished, RunOutcome.Success, null, 1, 1, 1, 0, null, log);
            }
            string oldLog = Path.Combine(logs, "2026-01", "old.log");
            string newLog = Path.Combine(logs, "2026-12", "new.log");
            RunHistory.Append(history, Run(a, now.AddDays(-100), oldLog));
            RunHistory.Append(history, Run(b, now.AddDays(-40), outside));      // log path outside the logs folder
            RunHistory.Append(history, Run(a, now.AddDays(-1), newLog));
            File.AppendAllText(history, "not json\n");                         // unreadable lines are kept
            RunHistory.Append(history, Run(b, now, null));

            Assert.HasCount(4, RunHistory.Read(history));
            Assert.AreEqual(now, RunHistory.Read(history)[0].Finished, "most recent first");

            // Retention: 90 days removes only the 100-day-old run, its log and its now empty month folder.
            Assert.AreEqual(1, RunHistory.ApplyRetention(history, logs, 90, now));
            Assert.IsFalse(File.Exists(oldLog));
            Assert.IsFalse(Directory.Exists(Path.Combine(logs, "2026-01")));
            Assert.IsTrue(File.Exists(newLog));
            Assert.HasCount(3, RunHistory.Read(history));

            // Clear all runs of job b: a log path outside the logs folder is never deleted.
            Assert.AreEqual(2, RunHistory.Remove(history, logs, r => r.JobId == b));
            Assert.IsTrue(File.Exists(outside));
            var left = RunHistory.Read(history);
            Assert.HasCount(1, left);
            Assert.AreEqual(a, left[0].JobId);
            StringAssert.Contains(File.ReadAllText(history), "not json");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void OwnerCheckError_IsExplained()
    {
        string message = Pbs.Core.Protocol.PbsApiClient.DescribeError(400,
            """{"message":"backup owner check failed (backup@pbs!windows != backup@pbs)\n"}""", "Bad Request");
        StringAssert.Contains(message, "belongs to backup@pbs,");
        StringAssert.Contains(message, "signs in as backup@pbs!windows");
        StringAssert.Contains(message, "Change Owner");
    }

    [TestMethod]
    public void DonatePrompt_FollowsTheSchedule()
    {
        string file = Path.Combine(Path.GetTempPath(), $"pbs-donate-{Guid.NewGuid():N}.json");
        try
        {
            const double day = 86400, t0 = 1_800_000_000;
            var prompt = new DonatePrompt(file);
            Assert.IsFalse(prompt.ShouldShow(t0), "never on first use");
            Assert.IsFalse(prompt.ShouldShow(t0 + 13 * day));
            Assert.IsTrue(prompt.ShouldShow(t0 + 14 * day));

            // "Maybe later" waits 30, then 60, then 90 days, and stays at 90.
            double t = t0 + 14 * day;
            foreach (int wait in new[] { 30, 60, 90, 90 })
            {
                prompt.Answer(DonateAnswer.Later, t);
                Assert.IsFalse(prompt.ShouldShow(t + (wait - 1) * day), $"{wait} days");
                Assert.IsTrue(prompt.ShouldShow(t + wait * day), $"{wait} days");
                t += wait * day;
            }

            prompt.Answer(DonateAnswer.Never, t);
            Assert.IsFalse(prompt.ShouldShow(t + 1000 * day));

            File.WriteAllText(file, "not json");   // damaged state starts the clock again
            Assert.IsFalse(prompt.ShouldShow(t));
            Assert.IsTrue(prompt.ShouldShow(t + 14 * day));
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void OnlyConnectionFailuresAreRetried()
    {
        static bool Retry(Exception ex) => Pbs.Core.Protocol.ConnectionFailure.IsTemporary(ex);
        var refused = new System.Net.Sockets.SocketException(10013);
        Assert.IsTrue(Retry(refused));
        Assert.IsTrue(Retry(new IOException("Upload failed", new HttpRequestException("send", new IOException("lost")))));
        Assert.IsTrue(Retry(new Pbs.Core.Protocol.PbsException(400, "unable to acquire lock on backup group")));
        Assert.IsFalse(Retry(new Pbs.Core.Protocol.PbsException(401, "Authentication failed")));
        Assert.IsFalse(Retry(new IOException("Cannot read C:\\data")));
        Assert.IsFalse(Retry(new System.Security.Authentication.AuthenticationException("certificate", refused)));
    }

    [TestMethod]
    public void OpenForAttributes_ReadsSizeAndTimeEvenWhenLocked()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[1234]);
            var time = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, time);
            using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            using var handle = Pbs.Core.Native.Win32.OpenForAttributes(path);
            Assert.AreEqual(1234L, RandomAccess.GetLength(handle));
            Assert.AreEqual(time, File.GetLastWriteTimeUtc(handle));
            Assert.IsFalse(File.GetAttributes(handle).HasFlag(FileAttributes.Directory));
        }
        finally { File.Delete(path); }
    }

    private sealed class TestSession(Stream s) : Pbs.Core.Protocol.PbsSession(s)
    {
        public async Task GetAsync(CancellationToken ct)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "x"), ct);
        }
    }

    [TestMethod]
    public async Task LostConnection_SaysHowItEnded()
    {
        var ct = TestContext.CancellationToken;
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        await using var session = new TestSession(client.GetStream());

        var request = session.GetAsync(ct);
        _ = await server.GetStream().ReadAsync(new byte[4096], ct);
        server.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);   // the server ends the session

        foreach (var task in new[] { request, session.GetAsync(ct) })     // the open request and the next one
        {
            var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => task);
            Assert.Contains("the server closed the connection at", ex.Message);
            Assert.IsTrue(Pbs.Core.Protocol.ConnectionFailure.IsTemporary(ex));
        }
    }

    [TestMethod]
    public void VerificationProgress_FollowsTheExpectedTime()
    {
        static double? At(double? time) => new BackupProgress("x", 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, TimeFraction: time).Fraction;
        Assert.IsNull(At(null));          // no earlier verification: no percentage
        Assert.AreEqual(0.4, At(0.4));
        Assert.AreEqual(0.99, At(1.7));   // slower than last time
    }

    [TestMethod]
    public void GroupLock_IsRecognized()
    {
        static bool Locked(string m) => Pbs.Core.Protocol.ConnectionFailure.IsLocked(new Pbs.Core.Protocol.PbsException(400, m));
        Assert.IsTrue(Locked("HTTP 400 Bad Request (unable to acquire backup group lock \"/run/x\" while creating locked backup group \"/mnt/y\")"));
        Assert.IsFalse(Locked("HTTP 400 Bad Request (backup is blocked)"));
    }

    [TestMethod]
    public void StorageSpace_WarnsBeforeTheServerIsFull()
    {
        const long gb = 1L << 30;
        var now = new DateTime(2026, 12, 13, 12, 0, 0);
        StorageSpace Space(long availGb, int? fullInDays = null) =>
            new(500 * gb, availGb * gb, fullInDays is { } d ? new DateTimeOffset(now.AddDays(d)).ToUnixTimeSeconds() : null, now);
        Assert.IsNull(Space(200).Warning());
        Assert.IsNull(Space(200, 60).Warning());       // full in two months: too early to warn
        Assert.IsNull(Space(200, -5).Warning());       // a date in the past: usage is not growing
        Assert.IsNull(Space(200, 7).Warning());        // 40% free: the forecast follows one large first backup
        Assert.IsNull(Space(90).Warning());
        Assert.IsNotNull(Space(90, 7).Warning());
        Assert.IsNotNull(Space(40).Warning());
        Assert.IsFalse(Space(1).IsFull());
        Assert.IsTrue(Space(0).IsFull());
        Assert.IsFalse(new StorageSpace(10 * gb, gb / 2, null, now).IsFull());   // small datastore: 1% instead of 1 GB
    }

    [TestMethod]
    public void StorageFull_IsRecognizedAndNotRetried()
    {
        static Exception Upload(string m) => new IOException("Upload failed", new Pbs.Core.Protocol.PbsException(400, m));
        var full = Upload("inserting chunk on store 'Backups' failed for dedd2be4 - write failed: No space left on device (os error 28)");
        Assert.IsTrue(StorageSpace.IsFullError(full));
        Assert.IsFalse(Pbs.Core.Protocol.ConnectionFailure.IsTemporary(full));
        Assert.IsFalse(StorageSpace.IsFullError(Upload("backup is blocked")));
        Assert.IsFalse(StorageSpace.IsFullError(new IOException("No space left on device")));   // not from the server
    }

    [TestMethod]
    public void KeepAwake_RequestIsAccepted()
    {
        using var awake = new Pbs.Core.Native.KeepAwake("Parachute test");
        Assert.IsTrue(awake.IsActive);
    }

    [TestMethod]
    public void JobsShareAGroupOnlyWithTheSameData()
    {
        static JobConfig Job(string[] sources, RetentionPolicy? keep = null, params string[] excludes) =>
            new() { Sources = [.. sources], Excludes = [.. excludes], Retention = keep };

        var scheduled = Job([@"C:\Users\Ana\Documents", @"D:\"], new RetentionPolicy(KeepDaily: 7));
        Assert.IsTrue(JobGroups.SameData(scheduled, Job([@"d:\", @"C:\Users\Ana\Documents\"])));                 // order, case, trailing \, no retention
        Assert.IsTrue(JobGroups.SameData(scheduled, Job([@"C:\Users\Ana\Documents", @"D:\"], new RetentionPolicy(KeepDaily: 7))));
        Assert.IsFalse(JobGroups.SameData(scheduled, Job([@"C:\Users\Ana\Documents"])));                       // other folders
        Assert.IsFalse(JobGroups.SameData(scheduled, Job([@"C:\Users\Ana\Documents", @"D:\"], null, "*.tmp")));  // other excludes
        Assert.IsFalse(JobGroups.SameData(scheduled, Job([@"C:\Users\Ana\Documents", @"D:\"], new RetentionPolicy(KeepDaily: 3))));
    }
}
