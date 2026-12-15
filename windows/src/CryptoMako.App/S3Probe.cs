using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using CryptoMako.S3;
using CryptoMako.Vault;

namespace CryptoMako.App;

public enum ProbeLamp { Unknown, Ok, Fail, Skip }

public sealed class S3ProbeResult
{
    public ProbeLamp Dns { get; init; }
    public ProbeLamp Tcp { get; init; }
    public ProbeLamp Https { get; init; }
    public ProbeLamp List { get; init; }
    /// <summary>S3/list problem in plain language (List lamp tooltip).</summary>
    public string Detail { get; init; } = "";
    /// <summary>TLS handshake outcome or failure reason (HTTPS lamp tooltip).</summary>
    public string HttpsDetail { get; init; } = "";
}

public static class S3Probe
{
    public static readonly TimeSpan TlsTimeout = TimeSpan.FromSeconds(8);

    public static async Task<S3ProbeResult> ProbeAsync(
        VaultSettings settings,
        string? secretKey,
        AppPreferences? prefs = null,
        string? proxyPassword = null,
        CancellationToken ct = default)
    {
        if (settings.IsLocal)
        {
            return new S3ProbeResult
            {
                Dns = ProbeLamp.Skip,
                Tcp = ProbeLamp.Skip,
                Https = ProbeLamp.Skip,
                List = ProbeLamp.Skip,
                Detail = "local mode",
            };
        }

        prefs ??= new AppPreferences();

        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(settings.Endpoint))
            Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out endpoint);
        if (endpoint is null && !string.IsNullOrWhiteSpace(settings.Endpoint))
            return new S3ProbeResult { Dns = ProbeLamp.Fail, Detail = "bad endpoint URL" };

        var dns = ProbeLamp.Unknown;
        var tcp = ProbeLamp.Unknown;
        if (endpoint is not null)
        {
            try
            {
                var addresses = await System.Net.Dns.GetHostAddressesAsync(endpoint.Host, ct);
                dns = addresses.Length > 0 ? ProbeLamp.Ok : ProbeLamp.Fail;
            }
            catch (Exception ex)
            {
                return new S3ProbeResult { Dns = ProbeLamp.Fail, HttpsDetail = ex.Message, Detail = ex.Message };
            }

            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                var port = endpoint.IsDefaultPort ? (endpoint.Scheme == Uri.UriSchemeHttp ? 80 : 443) : endpoint.Port;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(endpoint.Host, port, cts.Token);
                tcp = ProbeLamp.Ok;
            }
            catch (Exception ex)
            {
                return new S3ProbeResult { Dns = dns, Tcp = ProbeLamp.Fail, Https = ProbeLamp.Unknown, Detail = ex.Message };
            }
        }

        // HTTPS lamp: its own TLS handshake, independent of any later HTTP/S3 result.
        var https = ProbeLamp.Unknown;
        var httpsDetail = "";
        if (endpoint is not null)
        {
            if (string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                https = ProbeLamp.Skip;
                httpsDetail = "Not applicable: the endpoint is http:// (no TLS). CryptoMako requires https://.";
            }
            else if (string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                var tls = await CheckTlsAsync(endpoint, ct);
                https = tls.Ok ? ProbeLamp.Ok : ProbeLamp.Fail;
                httpsDetail = tls.Detail;
            }
            else
            {
                https = ProbeLamp.Fail;
                httpsDetail = "Endpoint must start with https://";
            }
        }

        if (endpoint is null
            || string.IsNullOrWhiteSpace(settings.Bucket)
            || string.IsNullOrWhiteSpace(settings.AccessKey)
            || string.IsNullOrEmpty(secretKey))
        {
            return new S3ProbeResult
            {
                Dns = dns,
                Tcp = tcp,
                Https = https,
                List = ProbeLamp.Fail,
                Detail = "incomplete S3 settings or missing secret",
                HttpsDetail = httpsDetail,
            };
        }

        if (https != ProbeLamp.Ok)
        {
            // No TLS (failed, plain http, or bad scheme): the S3 list cannot succeed either.
            return new S3ProbeResult
            {
                Dns = dns,
                Tcp = tcp,
                Https = https,
                List = ProbeLamp.Fail,
                Detail = https == ProbeLamp.Fail ? "TLS failed: " + httpsDetail : httpsDetail,
                HttpsDetail = httpsDetail,
            };
        }

        try
        {
            var s3 = S3Settings.From(settings.Endpoint, settings.Region, settings.Bucket, settings.AccessKey, secretKey, settings.PathStyle);
            using var http = S3ObjectStore.CreateHttpClient(prefs, proxyPassword);
            using var store = new S3ObjectStore(s3, http);
            var prefix = settings.NormalizedPrefix;
            _ = await store.ListImmediateAsync(prefix, ct);
            return new S3ProbeResult { Dns = dns, Tcp = tcp, Https = https, List = ProbeLamp.Ok, Detail = "ok", HttpsDetail = httpsDetail };
        }
        catch (Exception ex)
        {
            // S3 problems (403, wrong key, web page, bad listing) belong on the List lamp only.
            return new S3ProbeResult
            {
                Dns = dns,
                Tcp = tcp,
                Https = https,
                List = ProbeLamp.Fail,
                Detail = S3ErrorExplainer.HumanReadable(ex, settings.Bucket).Replace('\n', ' '),
                HttpsDetail = httpsDetail,
            };
        }
    }

    public readonly record struct TlsCheck(bool Ok, string Detail);

    /// <summary>TLS handshake with SNI = host and normal certificate validation.</summary>
    public static async Task<TlsCheck> CheckTlsAsync(Uri endpoint, CancellationToken ct = default)
    {
        var port = endpoint.IsDefaultPort ? 443 : endpoint.Port;
        var policyErrors = SslPolicyErrors.None;
        X509Certificate2? serverCert = null;
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TlsTimeout);
            await client.ConnectAsync(endpoint.Host, port, cts.Token);
            await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
                (_, cert, _, errors) =>
                {
                    policyErrors = errors;
                    if (cert is not null) serverCert = new X509Certificate2(cert);
                    return errors == SslPolicyErrors.None;
                });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = endpoint.Host,
            }, cts.Token);
            return new TlsCheck(true, $"TLS OK ({ssl.SslProtocol})");
        }
        catch (Exception ex)
        {
            var timedOut = ex is OperationCanceledException && !ct.IsCancellationRequested;
            return new TlsCheck(false, DescribeTlsFailure(ex, policyErrors, serverCert, endpoint.Host, timedOut));
        }
        finally
        {
            serverCert?.Dispose();
        }
    }

    /// <summary>Plain-language reason for a failed TLS handshake.</summary>
    public static string DescribeTlsFailure(Exception ex, SslPolicyErrors errors, X509Certificate2? cert, string host, bool timedOut)
    {
        if (timedOut)
            return "TLS handshake timed out.";
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            return $"Certificate name mismatch: the server's certificate is not issued for {host}.";
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            return "The server did not present a certificate.";
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            if (cert is not null)
            {
                var now = DateTime.Now;
                if (cert.NotAfter < now)
                    return $"The server's certificate expired on {cert.NotAfter:yyyy-MM-dd}.";
                if (cert.NotBefore > now)
                    return $"The server's certificate is not valid before {cert.NotBefore:yyyy-MM-dd}.";
            }
            return "The server's certificate is not trusted (unknown or self-signed issuer, or incomplete chain).";
        }
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException)
                return "TLS handshake failed: " + e.Message + " (is this port plain HTTP instead of HTTPS?)";
            if (e is System.Net.Sockets.SocketException or IOException)
                return "Connection failed during the TLS handshake: " + e.Message;
        }
        return "TLS handshake failed: " + ex.Message;
    }
}
