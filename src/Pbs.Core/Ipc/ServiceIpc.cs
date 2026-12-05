using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pbs.Core.Backup;
using Pbs.Core.Config;

namespace Pbs.Core.Ipc;

public enum IpcOp { Status, Run, Cancel, Reload }

public sealed record IpcRequest(IpcOp Op, Guid? JobId = null);

public sealed record IpcResponse(bool Ok, string? Error = null, ServiceStatus? Status = null);

public sealed record ServiceStatus(
    string Version,
    DateTime Started,
    ActiveRun? Active,
    List<Guid> Queued,
    List<JobStatus> Jobs);

public sealed record ActiveRun(Guid JobId, string JobName, DateTime Started, BackupProgress Progress, string? LastMessage);

public sealed record JobStatus(Guid JobId, string Name, bool Enabled, DateTime? NextRun, JobState State);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
internal sealed partial class IpcJson : JsonSerializerContext;

/// <summary>Length-prefixed JSON messages over the service's named pipe.</summary>
public static class IpcFraming
{
    private const int MaxMessage = 16 * 1024 * 1024;

    public static async Task WriteAsync<T>(Stream s, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, CancellationToken ct)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value, info);
        byte[] len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, body.Length);
        await s.WriteAsync(len, ct);
        await s.WriteAsync(body, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<T?> ReadAsync<T>(Stream s, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, CancellationToken ct)
    {
        byte[] len = new byte[4];
        await s.ReadExactlyAsync(len, ct);
        int n = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (n is < 0 or > MaxMessage) throw new InvalidDataException("Invalid IPC message length.");
        byte[] body = new byte[n];
        await s.ReadExactlyAsync(body, ct);
        return JsonSerializer.Deserialize(body, info);
    }

    public static Task WriteRequestAsync(Stream s, IpcRequest r, CancellationToken ct) => WriteAsync(s, r, IpcJson.Default.IpcRequest, ct);
    public static Task<IpcRequest?> ReadRequestAsync(Stream s, CancellationToken ct) => ReadAsync(s, IpcJson.Default.IpcRequest, ct);
    public static Task WriteResponseAsync(Stream s, IpcResponse r, CancellationToken ct) => WriteAsync(s, r, IpcJson.Default.IpcResponse, ct);
    public static Task<IpcResponse?> ReadResponseAsync(Stream s, CancellationToken ct) => ReadAsync(s, IpcJson.Default.IpcResponse, ct);
}

/// <summary>Client used by the app. One short connection per request.</summary>
public static class ServiceClient
{
    public static async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken ct = default)
    {
        await using var pipe = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(TimeSpan.FromSeconds(2), ct);
        }
        catch (TimeoutException)
        {
            return new IpcResponse(false, "The Parachute backup service is not running.");
        }
        catch (UnauthorizedAccessException)
        {
            return new IpcResponse(false, "Access to the backup service was denied (administrator rights are required).");
        }
        catch (IOException ex)
        {
            return new IpcResponse(false, $"The backup service could not be reached: {ex.Message}");
        }
        // Anyone can create a pipe with this name while the service is not running: talk only to the service itself.
        int? server = Native.Win32.PipeServerProcessId(pipe.SafePipeHandle);
        if (server is null || server != Native.Win32.ServiceProcessId(AppPaths.ServiceName))
            return new IpcResponse(false, $"The pipe {AppPaths.PipeName} does not belong to the Parachute backup service (process {server?.ToString() ?? "unknown"}).");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await IpcFraming.WriteRequestAsync(pipe, request, timeout.Token);
            return await IpcFraming.ReadResponseAsync(pipe, timeout.Token) ?? new IpcResponse(false, "Empty response from the service.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new IpcResponse(false, "The backup service did not answer in time.");
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            return new IpcResponse(false, $"The connection to the backup service failed: {ex.Message}");
        }
    }

    public static Task<IpcResponse> StatusAsync(CancellationToken ct = default) => SendAsync(new IpcRequest(IpcOp.Status), ct);
    public static Task<IpcResponse> RunAsync(Guid jobId, CancellationToken ct = default) => SendAsync(new IpcRequest(IpcOp.Run, jobId), ct);
    public static Task<IpcResponse> CancelAsync(Guid jobId, CancellationToken ct = default) => SendAsync(new IpcRequest(IpcOp.Cancel, jobId), ct);
    public static Task<IpcResponse> ReloadAsync(CancellationToken ct = default) => SendAsync(new IpcRequest(IpcOp.Reload), ct);
}
