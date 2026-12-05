using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Pbs.Core.Config;
using Pbs.Core.Ipc;

namespace Pbs.Service;

/// <summary>Named-pipe endpoint for the app. Only SYSTEM and Administrators may connect.</summary>
public sealed class PipeServer(JobRunner runner, Scheduler scheduler, ILogger<PipeServer> logger) : BackgroundService
{
    private int _instances;   // open instances of our pipe (listening or connected)

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var security = new PipeSecurity();
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null), PipeAccessRights.FullControl, AccessControlType.Allow));

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                // While none of our instances exist, anyone could have created the name first (and would then
                // receive the app's requests): insist on creating the first instance, which fails in that case.
                var options = PipeOptions.Asynchronous;
                if (Volatile.Read(ref _instances) == 0) options |= PipeOptions.FirstPipeInstance;
                pipe = NamedPipeServerStreamAcl.Create(AppPaths.PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    options, 64 * 1024, 64 * 1024, security);
                Interlocked.Increment(ref _instances);
                await pipe.WaitForConnectionAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                if (pipe is not null) { await pipe.DisposeAsync(); Interlocked.Decrement(ref _instances); }
                break;
            }
            catch (UnauthorizedAccessException ex) when (pipe is null)
            {
                logger.LogError(ex, "Another process owns the pipe name {Pipe}; the app cannot reach the service until it is gone", AppPaths.PipeName);
                await Task.Delay(5000, stoppingToken);
                continue;
            }
            catch (Exception ex)
            {
                if (pipe is not null) { await pipe.DisposeAsync(); Interlocked.Decrement(ref _instances); }
                logger.LogError(ex, "Pipe server error");
                await Task.Delay(1000, stoppingToken);
                continue;
            }
            _ = Task.Run(() => HandleAsync(pipe, stoppingToken), CancellationToken.None);
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        try
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                var request = await IpcFraming.ReadRequestAsync(pipe, cts.Token);
                var response = request is null ? new IpcResponse(false, "Empty request") : Handle(request);
                await IpcFraming.WriteResponseAsync(pipe, response, cts.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException) { }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to handle an IPC request");
            }
        }
        finally
        {
            await pipe.DisposeAsync();
            Interlocked.Decrement(ref _instances);
        }
    }

    private IpcResponse Handle(IpcRequest request)
    {
        switch (request.Op)
        {
            case IpcOp.Status:
                var (active, queued) = runner.Snapshot();
                return new IpcResponse(true, Status: new ServiceStatus(JobRunner.Version, runner.Started, active, queued, scheduler.Describe()));

            case IpcOp.Run when request.JobId is { } id:
                var job = ConfigStore.Load().FindJob(id);
                if (job is null) return new IpcResponse(false, "Unknown job.");
                return runner.Enqueue(id, "started manually")
                    ? new IpcResponse(true)
                    : new IpcResponse(false, $"'{job.Name}' is already queued or running.");

            case IpcOp.Cancel when request.JobId is { } id:
                return runner.Cancel(id) ? new IpcResponse(true) : new IpcResponse(false, "The job is not running.");

            case IpcOp.Reload:
                scheduler.Reload();
                return new IpcResponse(true);

            default:
                return new IpcResponse(false, "Unsupported request.");
        }
    }
}
