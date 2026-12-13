using System.Runtime.InteropServices;
using System.Windows;

namespace Pbs.Setup;

internal static class Program
{
    private const uint LoadLibrarySearchSystem32 = 0x800;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint flags);

    [STAThread]
    private static int Main(string[] args)
    {
        // Setup runs elevated from the Downloads folder: never load a DLL that lies next to it.
        SetDefaultDllDirectories(LoadLibrarySearchSystem32);
        System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
#if DEBUG
        if (args.Contains("--check")) return Check();
        if (args.Length >= 2 && args[0] == "--pretend") Installer.Pretend = args[1];
#endif
        new Application().Run(new SetupWindow());
        return 0;
    }

#if DEBUG
    /// <summary>Downloads and checks the latest release without changing anything; writes the result to a file.</summary>
    private static int Check()
    {
        string log = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "check.txt");
        try
        {
            var release = Installer.FindLatestAsync(CancellationToken.None).GetAwaiter().GetResult();
            int last = -1;
            using var download = Installer.DownloadAsync(release, p => last = p, CancellationToken.None).GetAwaiter().GetResult();
            File.WriteAllText(log, $"ok: {release.Version} {Path.GetFileName(download.Package)} {new FileInfo(download.Package).Length} bytes, " +
                $"progress {last}%, installed {Installer.InstalledVersion()}, other account: {Installer.SignedInAsSomeoneElse(out _)}");
            return 0;
        }
        catch (Exception ex) { File.WriteAllText(log, ex.ToString()); return 1; }
    }
#endif
}
