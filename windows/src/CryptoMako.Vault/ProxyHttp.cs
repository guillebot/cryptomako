using System.Net;

namespace CryptoMako.Vault;

/// <summary>Maps <see cref="AppPreferences"/> proxyMode onto an <see cref="HttpMessageHandler"/>.</summary>
public static class ProxyHttp
{
    public static HttpMessageHandler CreateHandler(AppPreferences prefs, string? proxyPassword = null)
    {
        var handler = new SocketsHttpHandler
        {
            // S3 never redirects a signed request to a useful place; following a 302 (e.g. the
            // TrueNAS web UI on port 443 -> /ui/) turns it into a 200 HTML page that later fails
            // as a JSON/XML parse error. Return the redirect so the caller can explain it.
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        ApplyProxy(handler, prefs, proxyPassword);
        return handler;
    }

    public static HttpClient CreateClient(AppPreferences prefs, string? proxyPassword = null)
    {
        // The 100 s limit for ordinary requests lives in SmallRequestTimeoutHandler, not in
        // HttpClient.Timeout: HttpClient.Timeout covers the whole request, including sending the
        // body, so it cut off streamed uploads of large files after 100 s. Streamed file uploads
        // (marked with MarkStreamingUpload) have no fixed limit here; the backup engine cancels
        // them only when they stop making progress.
        var handler = new SmallRequestTimeoutHandler(CreateHandler(prefs, proxyPassword), SmallRequestTimeout);
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>Limit for requests that are not streamed file uploads (listings, HEAD, small puts, downloads).</summary>
    public static TimeSpan SmallRequestTimeout { get; set; } = TimeSpan.FromSeconds(100);

    private static readonly HttpRequestOptionsKey<bool> StreamingUploadKey = new("CryptoMako.StreamingUpload");

    /// <summary>Marks a request whose body is streamed from a file, so the small-request timeout does not apply.</summary>
    public static void MarkStreamingUpload(HttpRequestMessage request) => request.Options.Set(StreamingUploadKey, true);

    internal static bool IsStreamingUpload(HttpRequestMessage request) =>
        request.Options.TryGetValue(StreamingUploadKey, out var marked) && marked;

    public static void ApplyProxy(SocketsHttpHandler handler, AppPreferences prefs, string? proxyPassword = null)
    {
        var mode = (prefs.ProxyMode ?? "system").Trim().ToLowerInvariant();
        switch (mode)
        {
            case "direct":
                handler.UseProxy = false;
                handler.Proxy = null;
                break;
            case "custom":
            {
                var host = (prefs.ProxyHost ?? "").Trim();
                if (string.IsNullOrEmpty(host) || prefs.ProxyPort <= 0 || prefs.ProxyPort > 65535)
                {
                    // Invalid custom → leave system default (fail soft for UI; Sync still needs HTTPS).
                    handler.UseProxy = true;
                    handler.Proxy = null;
                    break;
                }
                var proxy = new WebProxy(host, prefs.ProxyPort);
                var user = (prefs.ProxyUsername ?? "").Trim();
                if (!string.IsNullOrEmpty(user))
                {
                    proxy.Credentials = new NetworkCredential(user, proxyPassword ?? "");
                }
                handler.UseProxy = true;
                handler.Proxy = proxy;
                break;
            }
            default: // system
            {
                // Keep system proxy, but never tunnel loopback (local MinIO) through it —
                // system proxies often black-hole 127.0.0.1 and stall Sync on the last file.
                handler.UseProxy = true;
                handler.Proxy = new BypassLoopbackProxy(HttpClient.DefaultProxy);
                break;
            }
        }
    }

    /// <summary>Test helper: describe effective proxy mode after apply.</summary>
    public static string Describe(AppPreferences prefs)
    {
        var mode = (prefs.ProxyMode ?? "system").Trim().ToLowerInvariant();
        return mode switch
        {
            "direct" => "direct",
            "custom" when !string.IsNullOrWhiteSpace(prefs.ProxyHost) && prefs.ProxyPort is > 0 and <= 65535
                => $"custom:{prefs.ProxyHost}:{prefs.ProxyPort}",
            "custom" => "custom:invalid",
            _ => "system",
        };
    }

    /// <summary>Wraps the system proxy but always bypasses loopback hosts.</summary>
    private sealed class BypassLoopbackProxy : IWebProxy
    {
        private readonly IWebProxy _inner;

        public BypassLoopbackProxy(IWebProxy? inner) =>
            _inner = inner ?? new WebProxy { BypassProxyOnLocal = true };

        public ICredentials? Credentials
        {
            get => _inner.Credentials;
            set => _inner.Credentials = value;
        }

        public Uri? GetProxy(Uri destination) =>
            IsLoopback(destination) ? destination : _inner.GetProxy(destination);

        public bool IsBypassed(Uri host) =>
            IsLoopback(host) || _inner.IsBypassed(host);

        private static bool IsLoopback(Uri host) =>
            host.IsLoopback
            || string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.Host is "127.0.0.1" or "::1" or "[::1]";
    }

}

/// <summary>
/// Applies a wall-clock timeout to ordinary requests, the role HttpClient.Timeout used to play,
/// except for streamed file uploads, whose duration depends on the file size and link speed.
/// A timed-out request fails with <see cref="TaskCanceledException"/>, like HttpClient.Timeout did.
/// </summary>
internal sealed class SmallRequestTimeoutHandler : DelegatingHandler
{
    private readonly TimeSpan _timeout;

    public SmallRequestTimeoutHandler(HttpMessageHandler inner, TimeSpan timeout) : base(inner)
    {
        _timeout = timeout;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (ProxyHttp.IsStreamingUpload(request) || _timeout == Timeout.InfiniteTimeSpan)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);
        try
        {
            return await base.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"The request was canceled due to the configured HttpClient.Timeout of {_timeout.TotalSeconds:0} seconds elapsing.",
                ex is TaskCanceledException tce ? tce.InnerException ?? ex : ex);
        }
    }
}
