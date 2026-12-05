using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;

namespace Pbs.Core.Protocol;

/// <summary>Everything needed to talk to one datastore on a Proxmox Backup Server.</summary>
public sealed record PbsEndpoint(
    string Host,
    int Port,
    string TokenId,
    string Secret,
    string Datastore,
    string? Namespace = null,
    string? Fingerprint = null)
{
    public const int DefaultPort = 8007;

    public string AuthorizationValue => $"PBSAPIToken={TokenId}:{Secret}";

    public string Authority => Host.Contains(':') && !Host.StartsWith('[') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    public override string ToString() => $"{TokenId}@{Authority}:{Datastore}";
}

public static class PbsTls
{
    /// <summary>Normalizes "AA:BB:..." / "aabb..." to lowercase hex without separators.</summary>
    public static string? NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return null;
        var hex = new string([.. fingerprint.Where(Uri.IsHexDigit)]).ToLowerInvariant();
        return hex.Length == 64 ? hex : throw new FormatException("A certificate fingerprint is 32 bytes of SHA-256 (64 hex digits).");
    }

    /// <summary>Formats a fingerprint the way the PBS dashboard shows it (aa:bb:cc...).</summary>
    public static string FormatFingerprint(string hex) =>
        string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));

    public static string Sha256Fingerprint(X509Certificate certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>
    /// Certificate validation: with a pinned fingerprint only the exact leaf certificate is accepted
    /// (PBS uses self-signed certificates by default); otherwise normal chain validation applies.
    /// </summary>
    public static RemoteCertificateValidationCallback CreateValidator(string? fingerprint)
    {
        string? pinned = NormalizeFingerprint(fingerprint);
        return (_, cert, _, errors) =>
        {
            if (cert is null) return false;
            if (pinned is not null)
                return CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(pinned), SHA256.HashData(cert.GetRawCertData()));
            return errors == SslPolicyErrors.None;
        };
    }

    public static SslClientAuthenticationOptions ClientOptions(PbsEndpoint ep, bool http11Only) => new()
    {
        TargetHost = ep.Host,
        RemoteCertificateValidationCallback = CreateValidator(ep.Fingerprint),
        ApplicationProtocols = http11Only ? [SslApplicationProtocol.Http11] : null,
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
    };

    /// <summary>Connects without trusting anything and reports the server certificate.</summary>
    public static async Task<ServerCertificateInfo> ProbeAsync(string host, int port, CancellationToken ct = default)
    {
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await tcp.ConnectAsync(host, port, timeout.Token);

        X509Certificate2? seen = null;
        SslPolicyErrors seenErrors = SslPolicyErrors.None;
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, errors) =>
        {
            if (cert is not null) seen = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
            seenErrors = errors;
            return true;
        });
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token);
        if (seen is null) throw new IOException("The server did not present a certificate.");
        using (seen)
        {
            return new ServerCertificateInfo(
                Sha256Fingerprint(seen), seen.Subject, seen.Issuer,
                seen.NotBefore, seen.NotAfter, seenErrors == SslPolicyErrors.None);
        }
    }
}

public sealed record ServerCertificateInfo(
    string Fingerprint,
    string Subject,
    string Issuer,
    DateTime NotBefore,
    DateTime NotAfter,
    bool TrustedBySystem)
{
    public string DisplayFingerprint => PbsTls.FormatFingerprint(Fingerprint);
}

/// <summary>An error reported by the server (HTTP status + message).</summary>
public sealed class PbsException(int statusCode, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public int StatusCode { get; } = statusCode;

    public bool IsAuthenticationFailure => StatusCode is 401;
    public bool IsPermissionDenied => StatusCode is 403;
    public bool IsNotFound => StatusCode is 404;
}
