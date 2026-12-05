using System.Diagnostics;
using System.Security.Principal;
using Pbs.Core.Config;
using Pbs.Core.Restore;

namespace Pbs.Core.Tests;

[TestClass]
public sealed class SecurityTests
{
    private string _root = "";

    [TestInitialize]
    public void Init() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "pbs-sec-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Cleanup()
    {
        // Remove links first, so deleting the tree never walks into their targets.
        // (Recursive enumeration would follow them.)
        var pending = new Stack<string>([_root]);
        while (pending.TryPop(out var dir))
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) Directory.Delete(sub);
                else pending.Push(sub);
        Directory.Delete(_root, recursive: true);
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.AreEqual(0, p.ExitCode, "mklink /J failed");
    }

    [TestMethod]
    public void TrustedOwners_AreSystemAndAdministratorsOnly()
    {
        Assert.IsTrue(DataFolderSecurity.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
        Assert.IsTrue(DataFolderSecurity.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
        Assert.IsFalse(DataFolderSecurity.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)));
        Assert.IsFalse(DataFolderSecurity.IsTrustedOwner(WindowsIdentity.GetCurrent().User));
        Assert.IsFalse(DataFolderSecurity.IsTrustedOwner(null));
    }

    [TestMethod]
    public void DataFolder_WithJunctionInside_IsNotTrusted()
    {
        string data = Path.Combine(_root, "Parachute");
        Directory.CreateDirectory(Path.Combine(data, "secrets"));
        Junction(Path.Combine(data, "logs"), _root);
        Assert.IsFalse(DataFolderSecurity.IsTrusted(data, out string reason));
        StringAssert.Contains(reason, "link");
    }

    [TestMethod]
    public void DataFolder_ThatIsAFileOrMissing_IsNotTrusted()
    {
        string file = Path.Combine(_root, "Parachute");
        File.WriteAllText(file, "");
        Assert.IsFalse(DataFolderSecurity.IsTrusted(file, out _));
        Assert.IsFalse(DataFolderSecurity.IsTrusted(Path.Combine(_root, "missing"), out _));
    }

    [TestMethod]
    public void DataFolder_OwnedByTheUser_IsNotTrusted()
    {
        // Folders an unelevated test run creates are owned by the user: exactly what a squatter leaves behind.
        if (DataFolderSecurity.IsPrivileged) Assert.Inconclusive("Runs elevated: new folders are owned by Administrators.");
        Assert.IsFalse(DataFolderSecurity.IsTrusted(_root, out string reason));
        StringAssert.Contains(reason, "owned by");
    }

    [TestMethod]
    public void Restore_RefusesPathsThroughJunctions()
    {
        string target = Path.Combine(_root, "target");
        string elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(Path.Combine(target, "real"));
        Directory.CreateDirectory(elsewhere);
        Junction(Path.Combine(target, "docs"), elsewhere);

        Assert.IsNull(RestoreEngine.FindLinkOnPath(target, Path.Combine(target, "real", "a.txt")));
        Assert.IsNull(RestoreEngine.FindLinkOnPath(target, Path.Combine(target, "new", "deeper", "a.txt")));
        Assert.AreEqual(Path.Combine(target, "docs"), RestoreEngine.FindLinkOnPath(target, Path.Combine(target, "docs", "a.txt")));
        Assert.AreEqual(Path.Combine(target, "docs"), RestoreEngine.FindLinkOnPath(target, Path.Combine(target, "docs")));
        // The root itself is the user's choice and is not checked; anything outside it is refused.
        Assert.IsNull(RestoreEngine.FindLinkOnPath(Path.Combine(target, "docs"), Path.Combine(target, "docs", "a.txt")));
        Assert.IsNotNull(RestoreEngine.FindLinkOnPath(Path.Combine(target, "real"), Path.Combine(target, "docs", "a.txt")));
    }

    [TestMethod]
    public async Task PipeClient_CanIdentifyTheServerProcess()
    {
        string name = "pbs-test-" + Guid.NewGuid().ToString("N");
        await using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.FirstPipeInstance);
        var accept = server.WaitForConnectionAsync();
        await using var client = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut);
        await client.ConnectAsync(2000);
        await accept;
        Assert.AreEqual(Environment.ProcessId, Native.Win32.PipeServerProcessId(client.SafePipeHandle));

        // A second "first instance" of the same name is refused: that is what stops a squatter's pipe.
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => new System.IO.Pipes.NamedPipeServerStream(name,
            System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.FirstPipeInstance));

        // The Event Log service always runs (in a shared svchost); a service that does not exist has no process.
        Assert.IsNotNull(Native.Win32.ServiceProcessId("EventLog"));
        Assert.IsNull(Native.Win32.ServiceProcessId("Parachute-no-such-service"));
    }

    [TestMethod]
    public void ResetChildAcls_KeepsOnlyReadOnlyGrantsOnTheLogs()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        string logs = Path.Combine(_root, "logs"), secrets = Path.Combine(_root, "secrets");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(secrets);
        DataFolderSecurity.GrantRead(logs, me);
        DataFolderSecurity.GrantRead(secrets, me);
        AddRule(logs, users, System.Security.AccessControl.FileSystemRights.Modify);

        DataFolderSecurity.ResetChildAcls(new DirectoryInfo(_root), readableFolder: logs);

        CollectionAssert.AreEqual(new[] { me }, Explicit(logs));       // read grant kept, write grant gone
        Assert.AreEqual(0, Explicit(secrets).Length);                    // nothing explicit anywhere else

        static void AddRule(string dir, SecurityIdentifier sid, System.Security.AccessControl.FileSystemRights rights)
        {
            var info = new DirectoryInfo(dir);
            var sec = info.GetAccessControl();
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(sid, rights, System.Security.AccessControl.AccessControlType.Allow));
            info.SetAccessControl(sec);
        }
        static SecurityIdentifier[] Explicit(string dir) => new DirectoryInfo(dir).GetAccessControl()
            .GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>()
            .Select(r => (SecurityIdentifier)r.IdentityReference).Distinct().ToArray();
    }
}
