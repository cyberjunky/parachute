using System.Net.Sockets;
using Pbs.Core.Logging;
using Pbs.Core.Native;
using Pbs.Core.Updates;

namespace Pbs.Core.Tests;

[TestClass]
public sealed class UpdateTests
{
    private const string Sample = """
        # Changelog

        ## [Unreleased]

        - Not released.

        ## [1.10.0] - 2026-12-20

        ### Added

        - Ten.

        ## [1.9.1] - 2026-12-10

        - Nine one.

        ## [1.9.0] - 2026-12-01

        - Nine.
        """;

    [TestMethod]
    public void Changelog_ShowsOnlyTheVersionsInBetween()
    {
        foreach (string text in new[] { Sample.ReplaceLineEndings("\n"), Sample.ReplaceLineEndings("\r\n") })
        {
            var all = Changelog.Parse(text);
            CollectionAssert.AreEqual(new[] { "1.10.0", "1.9.1", "1.9.0" }, all.Select(e => e.Version.ToString()).ToList());
            Assert.AreEqual("2026-12-20", all[0].Date);
            Assert.AreEqual("### Added\n\n- Ten.", all[0].Text);

            var between = Changelog.Between(all, new Version(1, 9, 0), new Version(1, 10, 0));
            CollectionAssert.AreEqual(new[] { "1.10.0", "1.9.1" }, between.Select(e => e.Version.ToString()).ToList());
            Assert.IsEmpty(Changelog.Between(all, new Version(1, 10, 0), new Version(1, 9, 0)), "older version installed");
        }
    }

    [TestMethod]
    public void CodeSignature_RefusesOtherPrograms()
    {
        Assert.IsFalse(CodeSignature.IsParachute(typeof(UpdateTests).Assembly.Location), "not signed");
        Assert.IsFalse(CodeSignature.IsParachute(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")), "someone else's");
    }

    [TestMethod]
    public void UnixSocket_IsRecognized()
    {
        string dir = Directory.CreateTempSubdirectory("pbs-").FullName;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(dir, "s.sock")));
            Assert.AreEqual(NativeDirectory.ReparseTagUnixSocket, NativeDirectory.List(dir).Single().ReparseTag);
        }
        finally { Directory.Delete(dir, true); }
    }

    [TestMethod]
    public void JobLog_WritesDebugLinesOnlyWhenDetailed()
    {
        string dir = Directory.CreateTempSubdirectory("pbs-").FullName;
        try
        {
            foreach (bool detailed in new[] { false, true })
            {
                string file = Path.Combine(dir, $"{detailed}.log");
                using (var log = new FileJobLog(file) { Detailed = detailed }) { log.Debug("details"); log.Info("main"); }
                string text = File.ReadAllText(file);
                Assert.Contains("main", text);
                Assert.AreEqual(detailed, text.Contains("details"));
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
