namespace Pbs.App.Services;

/// <summary>Appends unexpected errors to %LocalAppData%\ProxmoxBackupClient\app-errors.log.</summary>
public static class CrashLog
{
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProxmoxBackupClient", "app-errors.log");

    public static void Write(string kind, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var info = new FileInfo(FilePath);
            if (info.Exists && info.Length > 1024 * 1024) info.Delete();   // keep it small
            File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind}: {ex}\r\n\r\n");
        }
        catch (Exception) { }
    }
}
