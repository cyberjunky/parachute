using System.Diagnostics;

namespace Pbs.Core.Backup;

/// <summary>
/// Limits upload speed with a token bucket that refills at <see cref="BytesPerSecond"/> and holds
/// at most one second of traffic. A request larger than the bucket is let through and paid back
/// later (the bucket goes negative), so chunks of any size pass while the average rate holds.
/// Thread-safe: all parallel chunk uploads of a run share one throttle.
/// </summary>
public sealed class UploadThrottle
{
    private readonly Lock _lock = new();
    private readonly long _timestampFrequency = Stopwatch.Frequency;
    private double _tokens;
    private long _last;

    public UploadThrottle(long bytesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytesPerSecond, 1024);
        BytesPerSecond = bytesPerSecond;
        _tokens = bytesPerSecond;
        _last = Stopwatch.GetTimestamp();
    }

    public long BytesPerSecond { get; }

    /// <summary>Megabits per second (as people quote link speeds) to bytes per second; null for no limit.</summary>
    public static UploadThrottle? FromMegabits(int megabitsPerSecond) =>
        megabitsPerSecond > 0 ? new UploadThrottle(megabitsPerSecond * 125_000L) : null;

    /// <summary>Waits until <paramref name="bytes"/> may be sent.</summary>
    public async ValueTask WaitAsync(long bytes, CancellationToken ct)
    {
        TimeSpan wait;
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            _tokens = Math.Min(BytesPerSecond, _tokens + (now - _last) * (double)BytesPerSecond / _timestampFrequency);
            _last = now;
            _tokens -= bytes;
            if (_tokens >= 0) return;
            wait = TimeSpan.FromSeconds(-_tokens / BytesPerSecond);
        }
        await Task.Delay(wait, ct);
    }
}
