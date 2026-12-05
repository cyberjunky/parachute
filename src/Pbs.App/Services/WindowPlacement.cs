using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pbs.App.Services;

/// <summary>The main window's last normal (not maximized) bounds in physical pixels, and whether it was maximized.</summary>
public sealed record WindowPlacementData(int X, int Y, int Width, int Height, bool Maximized);

/// <summary>
/// Remembers the window placement per user, in %LocalAppData%\ProxmoxBackupClient\window.json
/// (not in the machine-wide configuration, which belongs to all administrators and the service).
/// </summary>
public static class WindowPlacement
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProxmoxBackupClient", "window.json");

    public static WindowPlacementData? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var data = JsonSerializer.Deserialize(File.ReadAllText(FilePath), WindowJson.Default.WindowPlacementData);
            return data is { Width: > 100, Height: > 100 } ? data : null;
        }
        catch (Exception) { return null; }   // a damaged file just means default placement
    }

    public static void Save(WindowPlacementData data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data, WindowJson.Default.WindowPlacementData));
        }
        catch (Exception) { }
    }
}

[JsonSerializable(typeof(WindowPlacementData))]
internal sealed partial class WindowJson : JsonSerializerContext;
