using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Pbs.Core.Config;
using Pbs.Core.Ipc;

namespace Pbs.Service;

/// <summary>Named-pipe endpoint for the app. Only SYSTEM and Administrators may connect.</summary>
public sealed class PipeServer(JobRunner runner, Scheduler scheduler, ILogger<PipeServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var security = new PipeSecurity();
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null), PipeAccessRights.FullControl, AccessControlType.Allow));

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(AppPaths.PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 64 * 1024, 64 * 1024, security);
                await pipe.WaitForConnectionAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Pipe server error");
                await Task.Delay(1000, stoppingToken);
                continue;
            }
            _ = Task.Run(() => HandleAsync(pipe, stoppingToken), CancellationToken.None);
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        await using (pipe)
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
