using System.Runtime.InteropServices;
using System.Text;
using Pbs.Core.Native;

namespace Pbs.Core.Tests;

/// <summary>
/// A shadow copy is read through a volume device path (\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\).
/// .NET's Directory.Exists and FileSystemEnumerable see nothing at the root of such a path, which once
/// produced empty backups. A normal volume's device path has the same shape and needs no admin rights.
/// </summary>
[TestClass]
public sealed partial class NativeDirectoryTests
{
    private static string SystemVolumeDeviceRoot()
    {
        string drive = Path.GetPathRoot(Environment.SystemDirectory)![..2];   // "C:"
        var buffer = new char[1024];
        uint n = QueryDosDevice(drive, buffer, buffer.Length);
        Assert.IsGreaterThan(0u, n, "QueryDosDevice failed");
        string device = new string(buffer).Split('\0')[0];   // \Device\HarddiskVolumeN
        return @"\\?\GLOBALROOT" + device + @"\";
    }

    [TestMethod]
    public void VolumeDeviceRoot_CanBeStatedAndListed()
    {
        string root = SystemVolumeDeviceRoot();

        var stat = NativeDirectory.Stat(root);
        Assert.IsNotNull(stat, root);
        Assert.IsTrue(stat.Value.IsDirectory);

        var entries = NativeDirectory.List(root);
        Assert.Contains(e => e.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase) && e.IsDirectory, entries);
        Assert.Contains(e => e.Name.Equals("Users", StringComparison.OrdinalIgnoreCase), entries);
        CollectionAssert.AreEqual(entries.Select(e => e.Name).Order(StringComparer.Ordinal).ToList(), entries.Select(e => e.Name).ToList());
    }

    [TestMethod]
    public void List_MatchesDotNetForNormalFolders()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pbs-nd-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[1234]);
        File.WriteAllText(Path.Combine(dir, "ünï.txt"), "x");
        try
        {
            var entries = NativeDirectory.List(dir);
            CollectionAssert.AreEqual(new[] { "a.bin", "sub", "ünï.txt" }, entries.Select(e => e.Name).ToList());
            Assert.AreEqual(1234L, entries[0].Length);
            Assert.IsTrue(entries[1].IsDirectory);
            Assert.AreEqual(File.GetLastWriteTimeUtc(Path.Combine(dir, "a.bin")), entries[0].LastWriteUtc);

            Assert.IsNull(NativeDirectory.Stat(Path.Combine(dir, "missing")));
            Assert.AreEqual(1234L, NativeDirectory.Stat(Path.Combine(dir, "a.bin"))!.Value.Length);
            Assert.IsEmpty(NativeDirectory.List(Path.Combine(dir, "sub")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint QueryDosDevice(string deviceName, [Out] char[] targetPath, int max);
}
