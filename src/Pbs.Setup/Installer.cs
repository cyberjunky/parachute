using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text;
using System.Web.Script.Serialization;

namespace Pbs.Setup;

internal sealed class Release(Version version, string packageUrl, string packageName, string certificateUrl)
{
    public Version Version { get; } = version;
    public string PackageUrl { get; } = packageUrl;
    public string PackageName { get; } = packageName;
    public string CertificateUrl { get; } = certificateUrl;
}

/// <summary>The checked files of a release. They stay locked against changes until disposed, then they are deleted.</summary>
internal sealed class Download(string folder, string package, X509Certificate2 certificate, FileStream packageLock) : IDisposable
{
    public string Package { get; } = package;
    public X509Certificate2 Certificate { get; } = certificate;

    public void Dispose()
    {
        packageLock.Dispose();
        Certificate.Dispose();
        try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal sealed class SetupException(string message) : Exception(message);

/// <summary>Finds, downloads, checks and installs the latest release. The same steps as install.ps1.</summary>
internal static class Installer
{
    private const string Repository = "cyberjunky/parachute";
    /// <summary>Parachute's release signing certificate. Nothing else is ever trusted or installed.</summary>
    private const string Thumbprint = "E8AE99263A32CCA1EB9C2F3AC9E9C4E895F037FD";
    private const string Name = "Parachute";   // of the package and of the service

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ParachuteSetup");   // the GitHub API refuses requests without one
        return http;
    }

    public static async Task<Release> FindLatestAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        string json;
        try
        {
            using var response = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", timeout.Token);
            response.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new SetupException($"The latest version could not be looked up on GitHub. Check the internet connection.\n\n{ex.GetBaseException().Message}");
        }

        var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
        string tag = (string)root["tag_name"];
        var assets = ((object[])root["assets"]).Cast<Dictionary<string, object>>()
            .ToDictionary(a => (string)a["name"], a => (string)a["browser_download_url"]);
        string suffix = IsArm64() ? "-win-arm64.msix" : "-win-x64.msix";
        string? package = assets.Keys.FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (package is null || !assets.TryGetValue("Parachute.cer", out string certificate))
            throw new SetupException($"Release {tag} has no package for this computer.");
        return new Release(Version.Parse(tag.TrimStart('v')), assets[package], Path.GetFileName(package), certificate);
    }

    /// <summary>Downloads the package and checks that it is signed by Parachute.</summary>
    public static async Task<Download> DownloadAsync(Release release, Action<int> progress, CancellationToken ct)
    {
        string folder = Path.Combine(Path.GetTempPath(), "parachute-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        FileStream? file = null;
        try
        {
            var certificate = new X509Certificate2(await Http.GetByteArrayAsync(release.CertificateUrl));
            string package = Path.Combine(folder, release.PackageName);
            // Others may read the file (Windows has to install it) but not change it after the check.
            file = new FileStream(package, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            using (var response = await Http.GetAsync(release.PackageUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0, done = 0;
                using var body = await response.Content.ReadAsStreamAsync();
                var buffer = new byte[256 * 1024];
                int n;
                while ((n = await body.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    await file.WriteAsync(buffer, 0, n, ct);
                    done += n;
                    if (total > 0) progress((int)(done * 100 / total));
                }
                if (total > 0 && done != total) throw new IOException("The download is incomplete.");
            }
            file.Flush(true);
            file.Position = 0;
            if (certificate.Thumbprint != Thumbprint || SignerThumbprint(file) != Thumbprint)
                throw new SetupException("The download is not signed by Parachute. Nothing was installed.");

            // Reopen for reading only: Windows cannot open a package that another handle may write to.
            file.Dispose();
            file = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (SignerThumbprint(file) != Thumbprint) throw new SetupException("The download changed while it was checked. Nothing was installed.");
            return new Download(folder, package, certificate, file);
        }
        catch (Exception ex)
        {
            file?.Dispose();
            try { Directory.Delete(folder, true); } catch (IOException) { }
            if (ex is HttpRequestException or IOException) throw new SetupException($"The download failed: {ex.GetBaseException().Message}");
            throw;
        }
    }

    /// <summary>
    /// The certificate that signed the package. Windows itself checks on installation that the contents match the signature.
    /// </summary>
    private static string? SignerThumbprint(Stream package)
    {
        package.Position = 0;
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.GetEntry("AppxSignature.p7x") is not { } entry) return null;
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        byte[] data = memory.ToArray();   // "PKCX", then a PKCS #7 signature
        if (data.Length < 5 || Encoding.ASCII.GetString(data, 0, 4) != "PKCX") return null;
        var cms = new SignedCms();
        cms.Decode(data.Skip(4).ToArray());
        cms.CheckSignature(verifySignatureOnly: true);
        return cms.SignerInfos.Count == 1 ? cms.SignerInfos[0].Certificate?.Thumbprint : null;
    }

    /// <summary>Trusts the certificate, installs the package and waits for the backup service.</summary>
    public static void Install(Download download)
    {
        using (var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine))
        {
            store.Open(OpenFlags.ReadWrite);
            store.Add(download.Certificate);
        }
        RememberVersion();
        PowerShell($"Add-AppxPackage -Path '{download.Package.Replace("'", "''")}' -ForceApplicationShutdown");

        using var service = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName == Name)
            ?? throw new SetupException("Parachute was installed, but Windows did not register its backup service.");
        if (service.Status is not (ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)) service.Start();
        try { service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60)); }
        catch (System.ServiceProcess.TimeoutException) { throw new SetupException("Parachute was installed, but its backup service did not start."); }
    }

    /// <summary>
    /// Tells the new version which one it replaces, so it can show what changed. Versions that keep
    /// updates.json themselves have done that already.
    /// </summary>
    private static void RememberVersion()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Parachute");
        string file = Path.Combine(folder, "updates.json");
        try
        {
            if (Directory.Exists(folder) && !File.Exists(file) && InstalledVersion() is { } installed)
                File.WriteAllText(file, $"{{ \"lastVersion\": \"{installed.ToString(3)}\" }}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // only the list of changes is shorter
    }

#if DEBUG
    /// <summary>Shows the window as if this version ("none": no version) were installed.</summary>
    public static string? Pretend;
#endif

    public static Version? InstalledVersion() =>
#if DEBUG
        Pretend is not null ? (Version.TryParse(Pretend, out var pretended) ? pretended : null) :
#endif
        Version.TryParse(PowerShell($"(Get-AppxPackage -Name '{Name}' | Select-Object -First 1).Version").Trim(), out var v) ? v : null;

    /// <summary>Starts the app through Explorer, so it runs as the signed-in user and asks for rights itself.</summary>
    public static void StartApp()
    {
        string family = PowerShell($"(Get-AppxPackage -Name '{Name}' | Select-Object -First 1).PackageFamilyName").Trim();
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (family.Length > 0) Process.Start(explorer, $@"shell:AppsFolder\{family}!App")?.Dispose();
    }

    private static string PowerShell(string command)
    {
        string script = "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; " +
            "[Console]::OutputEncoding = [Text.Encoding]::UTF8; " +
            $"try {{ {command} }} catch {{ [Console]::Out.Write($_.Exception.Message); exit 1 }}";
        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var start = new ProcessStartInfo(Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        // Only Windows' own modules: the user's module folders must not run elevated here.
        start.EnvironmentVariables["PSModulePath"] = Path.Combine(system, @"WindowsPowerShell\v1.0\Modules");
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new SetupException($"Windows could not install Parachute.\n\n{output.Trim()}");
        return output;
    }

    private static bool IsArm64() =>
        IsWow64Process2(Process.GetCurrentProcess().Handle, out _, out ushort native) && native == 0xAA64;

    /// <summary>
    /// True when the prompt was confirmed with another account than the one signed in. Windows installs the app
    /// for the confirming account, so the signed-in user would not see it.
    /// </summary>
    public static bool SignedInAsSomeoneElse(out string signedIn)
    {
        signedIn = SessionInfo(7) + @"\" + SessionInfo(5);   // WTSDomainName, WTSUserName
        return signedIn.Length > 1 && !signedIn.Equals($@"{Environment.UserDomainName}\{Environment.UserName}", StringComparison.OrdinalIgnoreCase);
    }

    private static string SessionInfo(int kind)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, kind, out var buffer, out _)) return "";
        try { return Marshal.PtrToStringUni(buffer) ?? ""; }
        finally { WTSFreeMemory(buffer); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int kind, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
