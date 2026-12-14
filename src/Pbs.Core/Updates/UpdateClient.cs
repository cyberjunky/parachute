using System.Text.Json.Nodes;
using Pbs.Core.Config;

namespace Pbs.Core.Updates;

public sealed record UpdateRelease(Version Version, string? SetupUrl);

/// <summary>Looks up the latest release on GitHub and gets its Setup program. Nothing about this computer is sent.</summary>
public static class UpdateClient
{
    private const string Repository = "cyberjunky/parachute";
    public const string ReleasePage = $"https://github.com/{Repository}/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Parachute");   // the GitHub API refuses requests without one
        return http;
    }

    public static async Task<UpdateRelease> FindLatestAsync(CancellationToken ct = default)
    {
        var root = JsonNode.Parse(await Http.GetStringAsync($"https://api.github.com/repos/{Repository}/releases/latest", ct))!;
        string? setup = root["assets"]!.AsArray()
            .FirstOrDefault(a => (string?)a!["name"] == "ParachuteSetup.exe")?["browser_download_url"]?.GetValue<string>();
        return new UpdateRelease(Version.Parse(((string)root["tag_name"]!).TrimStart('v')), setup);
    }

    /// <summary>What changed after version <paramref name="from"/>, from the changelog of the release. Empty when it cannot be read.</summary>
    public static async Task<List<ChangelogEntry>> ChangesAsync(UpdateRelease release, Version from, CancellationToken ct = default)
    {
        try
        {
            string text = await Http.GetStringAsync($"https://raw.githubusercontent.com/{Repository}/v{release.Version}/CHANGELOG.md", ct);
            return Changelog.Between(Changelog.Parse(text), from, release.Version);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return []; }
    }

    /// <summary>
    /// Downloads ParachuteSetup.exe into the data folder, where only administrators can change it, and checks
    /// that Parachute signed it. Returns its path.
    /// </summary>
    public static async Task<string> DownloadSetupAsync(UpdateRelease release, CancellationToken ct = default)
    {
        if (release.SetupUrl is null) throw new InvalidDataException($"Release {release.Version} has no Setup program.");
        byte[] data = await Http.GetByteArrayAsync(release.SetupUrl, ct);
        AppPaths.EnsureDataDirectory();
        string file = Path.Combine(Directory.CreateDirectory(Path.Combine(AppPaths.DataDirectory, "update")).FullName, "ParachuteSetup.exe");
        AppPaths.WriteAtomic(file, data);
        if (!CodeSignature.IsParachute(file))
        {
            File.Delete(file);
            throw new InvalidDataException("The download is not signed by Parachute. Nothing was installed.");
        }
        return file;
    }
}
