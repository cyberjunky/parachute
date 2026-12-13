using System.Globalization;

namespace Pbs.Core.Protocol;

/// <summary>
/// Passes a session's connection through and remembers how it ended. HttpClient only reports that a
/// request could not be sent; who ended the connection, and when, is what explains a failed backup.
/// </summary>
internal sealed class MonitoredStream(Stream inner) : Stream
{
    private string? _endReason;
    private long _lastReceived = DateTime.UtcNow.Ticks;

    /// <summary>How and when the connection ended, or null while it is open.</summary>
    public string? EndReason => Volatile.Read(ref _endReason);

    private void Ended(string what)
    {
        string time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string last = new DateTime(Interlocked.Read(ref _lastReceived), DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        Interlocked.CompareExchange(ref _endReason, $"{what} at {time}; last data received at {last}", null);
    }

    private static string Describe(Exception ex) => ex.GetBaseException().Message.TrimEnd('.');

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        try
        {
            int n = await inner.ReadAsync(buffer, ct);
            if (n > 0) Interlocked.Exchange(ref _lastReceived, DateTime.UtcNow.Ticks);
            else if (buffer.Length > 0) Ended("the server closed the connection");
            return n;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Ended($"receiving failed ({Describe(ex)})");
            throw;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        try { await inner.WriteAsync(buffer, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Ended($"sending failed ({Describe(ex)})");
            throw;
        }
    }

    public override async Task FlushAsync(CancellationToken ct)
    {
        try { await inner.FlushAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Ended($"sending failed ({Describe(ex)})");
            throw;
        }
    }

    // HttpClient disposes the stream by itself when its keep-alive pings stay unanswered.
    private const string GivenUp = "this PC ended the connection, usually because the server stopped answering,";

    protected override void Dispose(bool disposing)
    {
        if (disposing) { Ended(GivenUp); inner.Dispose(); }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        Ended(GivenUp);
        await inner.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() => inner.Flush();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
