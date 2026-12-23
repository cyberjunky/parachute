using System.Globalization;
using System.Text;

namespace Pbs.Core.Logging;

public enum LogLevel { Debug, Info, Warning, Error }

public interface IJobLog
{
    void Write(LogLevel level, string message);
}

public static class JobLogExtensions
{
    extension(IJobLog log)
    {
        public void Debug(string message) => log.Write(LogLevel.Debug, message);
        public void Info(string message) => log.Write(LogLevel.Info, message);
        public void Warning(string message) => log.Write(LogLevel.Warning, message);
        public void Error(string message) => log.Write(LogLevel.Error, message);
    }
}

/// <summary>Plain-text log file per run, plus an optional live listener (UI / service status).</summary>
public sealed class FileJobLog : IJobLog, IDisposable
{
    private readonly StreamWriter _writer;
    private readonly Action<LogLevel, string>? _listener;
    private readonly Lock _lock = new();
    private int _warnings;

    public FileJobLog(string path, Action<LogLevel, string>? listener = null)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            new UTF8Encoding(false)) { AutoFlush = true };
        _listener = listener;
        Path = path;
    }

    public string Path { get; }

    /// <summary>Warning lines are capped so a backup with millions of locked files keeps a readable log.</summary>
    public int MaxWarnings { get; init; } = 2000;

    /// <summary>Also write debug lines (<c>AppSettings.DetailedLogs</c>).</summary>
    public bool Detailed { get; init; }

    public void Write(LogLevel level, string message)
    {
        if (level == LogLevel.Debug && !Detailed) return;
        lock (_lock)
        {
            if (level == LogLevel.Warning && ++_warnings > MaxWarnings)
            {
                if (_warnings == MaxWarnings + 1)
                    WriteLine(LogLevel.Warning, $"Further warnings are counted but not logged (limit {MaxWarnings}).");
                return;
            }
            WriteLine(level, message);
        }
        if (level != LogLevel.Debug) _listener?.Invoke(level, message);
    }

    private void WriteLine(LogLevel level, string message)
    {
        string tag = level switch { LogLevel.Debug => "DEBUG", LogLevel.Info => "INFO ", LogLevel.Warning => "WARN ", _ => "ERROR" };
        try { _writer.WriteLine($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {tag} {message}"); }
        catch (IOException) { }   // a full disk, for example: a log that cannot be written must not end the backup
    }

    public void Dispose()
    {
        try { _writer.Dispose(); } catch (IOException) { }
    }
}

/// <summary>A log that just forwards to a delegate (used by the UI for restores).</summary>
public sealed class DelegateJobLog(Action<LogLevel, string> sink) : IJobLog
{
    public void Write(LogLevel level, string message) => sink(level, message);
}

public static class Format
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Bytes(long bytes)
    {
        double v = bytes;
        int u = 0;
        while (Math.Abs(v) >= 1024 && u < Units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes:N0} B" : $"{v:0.##} {Units[u]}";
    }

    public static string Rate(long bytes, TimeSpan elapsed) =>
        elapsed.TotalSeconds < 0.5 ? "–" : Bytes((long)(bytes / elapsed.TotalSeconds)) + "/s";

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min"
        : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds} s"
        : $"{Math.Max(0, t.Seconds)} s";
}
