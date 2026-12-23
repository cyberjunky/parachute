using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Pbs.Core.Backup;
using Pbs.Core.Config;
using Pbs.Core.Logging;
using Pbs.Core.Pxar;
using Pbs.Core.Restore;
using Pbs.Service;

namespace Pbs.Core.Tests;

/// <summary>Problems that must cost one file or one run, not the rest.</summary>
[TestClass]
public sealed class ResilienceTests
{
    private static readonly PxarStat Dir = PxarStat.FromWindows(true, FileAttributes.Directory, DateTime.UnixEpoch);
    private static readonly PxarStat File1 = PxarStat.FromWindows(false, FileAttributes.Archive, new DateTime(2024, 5, 2, 8, 30, 15, 123, DateTimeKind.Utc));

    private string _root = "";

    [TestInitialize]
    public void Init() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "pbs-res-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, true);

    /// <summary>An archive with a damaged chunk: reading the contents at one place fails.</summary>
    private sealed class DamagedReader(byte[] data, long bad) : IRandomReader
    {
        public long Length => data.Length;
        public ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            if (offset == bad) throw new InvalidDataException("Chunk failed its checksum.");
            data.AsSpan((int)offset, buffer.Length).CopyTo(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    public async Task Restore_ContinuesAfterADamagedFile()
    {
        var stream = new MemoryStream();
        var enc = new PxarEncoder(b => stream.Write(b), Dir);
        enc.BeginDirectory("C", Dir);
        foreach (string name in new[] { "a.txt", "b.txt", "c.txt" })
        {
            enc.BeginFile(name, File1, 5);
            enc.WritePayload("hello"u8);
            enc.EndFile();
        }
        enc.EndDirectory();
        enc.Finish();
        byte[] archive = stream.ToArray();
        long bad = (await new PxarReader(new MemoryReader(archive)).LookupAsync("/C/b.txt"))!.PayloadOffset;
        var reader = new PxarReader(new DamagedReader(archive, bad));

        var result = await RestoreEngine.RunAsync((_, _) => Task.FromResult(reader), [new RestoreItem("x", (await reader.LookupAsync("/C"))!)],
            _root, OverwriteMode.Overwrite, new DelegateJobLog((_, _) => { }), null, CancellationToken.None);

        Assert.AreEqual(RunOutcome.Warning, result.Outcome);
        Assert.AreEqual(1, result.Errors);
        CollectionAssert.AreEquivalent(new[] { "a.txt", "c.txt" }, Directory.GetFiles(Path.Combine(_root, "C")).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public async Task IncompleteFile_DoesNotLookUnchanged()
    {
        var meta = new MemoryStream();
        var payload = new MemoryStream();
        var enc = new PxarEncoder(b => meta.Write(b), Dir, b => payload.Write(b));
        foreach (string name in new[] { "bad", "good" })
        {
            enc.BeginFile(name, File1, 5);
            enc.WritePayload("hello"u8);
            enc.EndFile(incomplete: name == "bad");
        }
        enc.Finish();
        var reader = new PxarReader(new MemoryReader(meta.ToArray()), new MemoryReader(payload.ToArray()));
        var bad = (await reader.LookupAsync("/bad"))!;
        Assert.AreEqual(File1, (await reader.LookupAsync("/good"))!.Stat);
        Assert.AreNotEqual(File1, bad.Stat);                  // so the next backup reads it again
        Assert.AreEqual(File1.MTime, bad.Stat.MTime);         // and a restore gives the right time
        var contents = new MemoryStream();
        await reader.CopyPayloadAsync(bad, contents, null, CancellationToken.None);
        Assert.AreEqual("hello", Encoding.UTF8.GetString(contents.ToArray()));
    }

    [TestMethod]
    [DataRow("log")]       // the log cannot be created
    [DataRow("state")]     // the state cannot be saved
    [DataRow("config")]    // the configuration cannot be read when the job starts
    public async Task Job_CanRunAgainAfterAProblem(string problem)
    {
        AppPaths.UseDataDirectory(_root);
        var job = new JobConfig { Name = "test", ServerId = Guid.NewGuid(), Sources = [@"C:\none"] };   // fails: no such server
        ConfigStore.Save(new AppConfig { Jobs = [job] });
        string logs = Path.Combine(AppPaths.LogsDirectory, DateTime.Now.ToString("yyyy-MM"));
        Directory.CreateDirectory(AppPaths.LogsDirectory);
        if (problem == "log") System.IO.File.WriteAllText(logs, "");
        if (problem == "state") Directory.CreateDirectory(AppPaths.StateFile);
        if (problem == "config") System.IO.File.WriteAllText(AppPaths.ConfigFile, "{ damaged");

        using var runner = new JobRunner(NullLogger<JobRunner>.Instance);
        await runner.StartAsync(CancellationToken.None);
        for (int run = 0; run < 2; run++)
        {
            Assert.IsTrue(runner.Enqueue(job.Id, "test"), $"run {run}");
            for (int i = 0; i < 100 && runner.Snapshot() is var (active, queued) && (active is not null || queued.Count > 0); i++) await Task.Delay(50);
            Assert.IsNull(runner.Snapshot().Active);
        }
        await runner.StopAsync(CancellationToken.None);
        if (problem == "log") Assert.AreEqual(RunOutcome.Failed, StateStore.Load()[job.Id].LastOutcome);   // it ran, and says so
    }

    [TestMethod]
    public async Task DataFolder_CanBeCheckedWhileFilesComeAndGo()
    {
        using var stop = new CancellationTokenSource();
        var churn = Task.Run(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                string dir = Path.Combine(_root, "logs", $"{i % 5}");
                Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(Path.Combine(dir, "x.tmp"), "");
                Directory.Delete(dir, true);
            }
        });
        try
        {
            for (int i = 0; i < 300; i++) Assert.IsNull(DataFolderSecurity.FindReparsePoint(new DirectoryInfo(_root)));
        }
        finally { stop.Cancel(); await churn; }
    }

    [TestMethod]
    public void Exclusions_UserVariablesAreReplaced()
    {
        string profile = Environment.GetEnvironmentVariable("USERPROFILE")!;
        Assert.AreEqual(profile + @"\Downloads", ExcludeFilter.ExpandVariables(@"%USERPROFILE%\Downloads"));
        Assert.AreEqual("# %USERPROFILE%", ExcludeFilter.ExpandVariables("# %USERPROFILE%"));
        Assert.IsTrue(ExcludeFilter.UsesUserVariable(@"%LocalAppData%\x"));
        Assert.IsFalse(ExcludeFilter.UsesUserVariable(@"%ProgramData%\x"));
    }
}
