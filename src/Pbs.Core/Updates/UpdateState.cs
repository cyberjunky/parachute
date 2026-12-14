using System.Text.Json;
using Pbs.Core.Config;

namespace Pbs.Core.Updates;

/// <summary>
/// What the app remembers about versions, in updates.json in the data folder. ParachuteSetup.exe writes
/// <see cref="LastVersion"/> when it updates a version that did not have this file yet.
/// </summary>
public sealed class UpdateState
{
    /// <summary>The version that ran last; a newer one shows what changed since.</summary>
    public string? LastVersion { get; set; }
    /// <summary>The latest release found by the last check.</summary>
    public string? Latest { get; set; }
    public DateTime? LastCheck { get; set; }
    /// <summary>The release a Windows notification was shown for: one per release.</summary>
    public string? Notified { get; set; }
    /// <summary>The release whose message on Home was closed.</summary>
    public string? Dismissed { get; set; }

    private static string FilePath => Path.Combine(AppPaths.DataDirectory, "updates.json");

    public static UpdateState Load()
    {
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(FilePath), CoreJson.Default.UpdateState) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    /// <summary>Returns false when it cannot be saved (the app runs without administrator rights).</summary>
    public bool Save()
    {
        try
        {
            AppPaths.WriteAtomic(FilePath, JsonSerializer.SerializeToUtf8Bytes(this, CoreJson.Default.UpdateState));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static Version? ToVersion(string? text) => Version.TryParse(text, out var v) ? v : null;
}
