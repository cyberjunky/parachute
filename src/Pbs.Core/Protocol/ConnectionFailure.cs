using System.Net.Sockets;

namespace Pbs.Core.Protocol;

/// <summary>Tells a failure that a later attempt can solve (network, standby) from one that needs the user.</summary>
public static class ConnectionFailure
{
    /// <summary>
    /// True when the connection could not be made or was lost, or when the server still holds the lock
    /// of a session that was cut off. Wrong credentials, certificates and file errors are not temporary.
    /// </summary>
    public static bool IsTemporary(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case System.Security.Authentication.AuthenticationException:
                    return false;
                case PbsException pbs:
                    return pbs.StatusCode is 502 or 503 or 504 || IsLocked(pbs);
                case SocketException or HttpRequestException or HttpIOException:
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the server refuses a new backup because another session still uses the backup group,
    /// usually one that was cut off and that the server has not noticed yet.
    /// </summary>
    public static bool IsLocked(Exception ex) =>
        ex is PbsException { Message: var message }
        && message.Contains("unable to acquire", StringComparison.OrdinalIgnoreCase)
        && message.Contains("lock", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the server's port accepts a connection within a few seconds.</summary>
    public static async Task<bool> IsReachableAsync(PbsEndpoint ep, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(ep.Host, ep.Port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
