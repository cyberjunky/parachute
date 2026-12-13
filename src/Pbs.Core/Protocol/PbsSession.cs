using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Pbs.Core.Protocol;

/// <summary>
/// A PBS protocol session: one TLS connection that starts as HTTP/1.1, is upgraded with
/// <c>Upgrade: proxmox-backup-protocol-v1</c> (or the reader protocol) and then speaks HTTP/2.
/// The upgraded stream is handed to <see cref="SocketsHttpHandler"/> through ConnectCallback,
/// so .NET's HTTP/2 stack provides multiplexing, flow control and keep-alive pings.
/// The connection can never be silently re-established: on the server, the session's state
/// (snapshot being written, known chunks) lives and dies with it.
/// </summary>
public abstract class PbsSession : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly MonitoredStream _connection;
    private Stream? _upgraded;
    private int _connectCalls;

    protected PbsSession(Stream upgraded)
    {
        _upgraded = _connection = new MonitoredStream(upgraded);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, _) =>
            {
                if (Interlocked.Increment(ref _connectCalls) != 1 || _upgraded is null)
                    throw new IOException("The connection to the backup server was lost; the session cannot be resumed.");
                return ValueTask.FromResult(_upgraded);
            },
            EnableMultipleHttp2Connections = false,
            MaxConnectionsPerServer = 1,
            InitialHttp2StreamWindowSize = 16 * 1024 * 1024 - 1,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(60),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
            UseCookies = false,
            UseProxy = false,
        };
        _http = new HttpClient(handler)
        {
            // Plain "http" + exact HTTP/2 = prior-knowledge h2 over the already-encrypted stream.
            BaseAddress = new Uri("http://pbs.session/"),
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
    }

    protected HttpClient Http => _http;

    /// <summary>Opens TLS, sends the upgrade request and returns the stream positioned after the 101 response.</summary>
    protected static async Task<Stream> UpgradeAsync(PbsEndpoint ep, string path, string protocol, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = 4 * 1024 * 1024,
            SendBufferSize = 4 * 1024 * 1024,
        };
        Stream? stream = null;
        try
        {
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                try { await socket.ConnectAsync(ep.Host, ep.Port, connectTimeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new SocketException((int)SocketError.TimedOut);
                }
            }
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
            stream = ssl;
            await ssl.AuthenticateAsClientAsync(PbsTls.ClientOptions(ep, http11Only: true), ct);

            string request =
                $"GET {path} HTTP/1.1\r\n" +
                $"Host: {ep.Authority}\r\n" +
                $"Authorization: {ep.AuthorizationValue}\r\n" +
                $"Upgrade: {protocol}\r\n" +
                "Connection: Upgrade\r\n" +
                "\r\n";
            await ssl.WriteAsync(Encoding.UTF8.GetBytes(request), ct);
            await ssl.FlushAsync(ct);

            var (status, reason, headers) = await ReadResponseHeadAsync(ssl, ct);
            if (status != 101)
            {
                string body = await ReadErrorBodyAsync(ssl, headers, ct);
                throw new PbsException(status, PbsApiClient.DescribeError(status, body, reason));
            }
            return ssl;
        }
        catch
        {
            if (stream is not null) await stream.DisposeAsync();
            else socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads the HTTP/1.1 response head one byte at a time: the server starts speaking HTTP/2
    /// right after the blank line, so nothing beyond it may be consumed.
    /// </summary>
    private static async Task<(int Status, string Reason, Dictionary<string, string> Headers)> ReadResponseHeadAsync(
        Stream s, CancellationToken ct)
    {
        var buf = new List<byte>(512);
        var one = new byte[1];
        while (true)
        {
            int n = await s.ReadAsync(one, ct);
            if (n == 0) throw new IOException("The backup server closed the connection during the protocol upgrade.",
                new SocketException((int)SocketError.ConnectionReset));
            buf.Add(one[0]);
            int c = buf.Count;
            if (c >= 4 && buf[c - 4] == '\r' && buf[c - 3] == '\n' && buf[c - 2] == '\r' && buf[c - 1] == '\n') break;
            if (c > 64 * 1024) throw new IOException("Oversized HTTP response head.");
        }

        var lines = Encoding.UTF8.GetString([.. buf]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var statusParts = lines[0].Split(' ', 3);
        if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out int status))
            throw new IOException($"Malformed HTTP status line: {lines[0]}");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return (status, statusParts.Length > 2 ? statusParts[2] : "", headers);
    }

    private static async Task<string> ReadErrorBodyAsync(Stream s, Dictionary<string, string> headers, CancellationToken ct)
    {
        if (!headers.TryGetValue("Content-Length", out var lenText) || !int.TryParse(lenText, out int len) || len <= 0)
            return "";
        len = Math.Min(len, 64 * 1024);
        var body = new byte[len];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try { await s.ReadExactlyAsync(body, cts.Token); }
        catch (Exception) { return ""; }
        return Encoding.UTF8.GetString(body);
    }

    protected async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // DefaultRequestVersion only applies to HttpClient's helpers; hand-built messages default to HTTP/1.1.
        request.Version = HttpVersion.Version20;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex) when (_connection.EndReason is { } reason)
        {
            throw new HttpRequestException($"The connection to the backup server was lost: {reason}", ex);
        }
        try
        {
            await PbsApiClient.EnsureSuccessAsync(response, ct);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    protected static string Query(params ReadOnlySpan<(string Key, string? Value)> pairs) => PbsApiClient.Query(pairs);

    public virtual async ValueTask DisposeAsync()
    {
        _http.Dispose();
        var s = Interlocked.Exchange(ref _upgraded, null);
        if (s is not null) await s.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
