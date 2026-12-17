using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using CryptoMako.Vault;

namespace CryptoMako.S3;

public sealed class S3Settings
{
    public required Uri Endpoint { get; init; }
    public required string Region { get; init; }
    public required string Bucket { get; init; }
    public required string AccessKey { get; init; }
    /// <summary>AWS secret access key. Cleared via <see cref="ClearSecretKey"/> on store dispose (string content not scrubbable).</summary>
    public string SecretKey { get; private set; } = "";
    /// <summary>True = /bucket/key path-style (MinIO); false = virtual-hosted.</summary>
    public bool PathStyle { get; init; } = true;

    public static S3Settings From(
        string endpoint,
        string region,
        string bucket,
        string accessKey,
        string secretKey,
        bool pathStyle = true)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid S3 endpoint URL.", nameof(endpoint));
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("S3 endpoint must be HTTPS.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(bucket))
            throw new ArgumentException("Bucket required.", nameof(bucket));
        if (string.IsNullOrWhiteSpace(accessKey))
            throw new ArgumentException("Access key required.", nameof(accessKey));
        if (string.IsNullOrWhiteSpace(secretKey))
            throw new ArgumentException("Secret key required.", nameof(secretKey));

        return new S3Settings
        {
            Endpoint = uri,
            Region = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region,
            Bucket = bucket,
            AccessKey = accessKey,
            SecretKey = secretKey,
            PathStyle = pathStyle,
        };
    }

    /// <summary>Drops the secret-key reference after unlock ends. Immutable string bytes may linger until GC.</summary>
    public void ClearSecretKey() => SecretKey = "";
}

/// <summary>
/// SigV4 HTTPS S3 client. Fail-closed: put/delete succeed only on HTTP 2xx.
/// </summary>
public sealed partial class S3ObjectStore : IObjectStore, IDisposable
{
    public static HttpClient CreateHttpClient(CryptoMako.Vault.AppPreferences? prefs = null, string? proxyPassword = null)
    {
        prefs ??= new CryptoMako.Vault.AppPreferences();
        return CryptoMako.Vault.ProxyHttp.CreateClient(prefs, proxyPassword);
    }

    private readonly S3Settings _settings;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public S3ObjectStore(S3Settings settings, HttpClient? httpClient = null, bool ownsHttpClient = false)
    {
        _settings = settings;
        if (httpClient is null)
        {
            _http = new HttpClient();
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = ownsHttpClient;
        }
    }

    public async Task<byte[]> GetObjectAsync(string key, CancellationToken ct = default)
    {
        using var req = BuildSignedRequest(HttpMethod.Get, key, query: null);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, key, "GET", ct);
        var data = await resp.Content.ReadAsByteArrayAsync(ct);
        ThrowIfWebPage(resp, data);
        return data;
    }

    public async Task<DownloadedObject> GetObjectWithETagAsync(string key, CancellationToken ct = default)
    {
        using var req = BuildSignedRequest(HttpMethod.Get, key, query: null);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, key, "GET", ct);
        var data = await resp.Content.ReadAsByteArrayAsync(ct);
        ThrowIfWebPage(resp, data);
        return new DownloadedObject(data, ReadETag(resp));
    }

    private static string? ReadETag(HttpResponseMessage resp) =>
        resp.Headers.ETag?.Tag?.Trim('"')
        ?? (resp.Headers.TryGetValues("ETag", out var vals) ? vals.FirstOrDefault()?.Trim('"') : null);

    private bool _conditionalUnsupported;

    /// <summary>
    /// Conditional PUT: If-Match &lt;etag&gt; when overwriting, If-None-Match: * when creating.
    /// HTTP 412 becomes <see cref="PreconditionFailedException"/>. 501, or 400/405 that names a
    /// precondition header, becomes <see cref="ConditionalRequestsUnsupportedException"/> so the
    /// vault layer can fall back to HEAD + ETag comparison. Returns the new ETag when sent.
    /// Once a provider rejects conditional headers, later puts on this store skip them.
    /// </summary>
    public async Task<string?> PutObjectConditionalAsync(string key, byte[] data, PutCondition condition, CancellationToken ct = default)
    {
        if (!condition.IsConditional)
        {
            await PutObjectAsync(key, data, ct);
            return null;
        }
        if (_conditionalUnsupported)
            return await ConditionalPut.HeadCompareThenPutAsync(this, key, data, condition, ct);

        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        if (condition.IfNoneMatchAny)
            extra["If-None-Match"] = "*";
        else
            extra["If-Match"] = "\"" + ConditionalPut.NormalizeETag(condition.IfMatchETag) + "\"";

        var hash = SigV4.Hex(SHA256.HashData(data));
        using var req = BuildSignedRequest(HttpMethod.Put, key, query: null, payloadHash: hash, extraHeaders: extra);
        req.Content = new ByteArrayContent(data);
        req.Content.Headers.ContentLength = data.Length;
        using var resp = await _http.SendAsync(req, ct);
        var status = (int)resp.StatusCode;
        if (status == 412)
            throw new PreconditionFailedException(key);
        if (status == 501 || ((status == 400 || status == 405) && await MentionsPreconditionHeaderAsync(resp, ct)))
        {
            _conditionalUnsupported = true;
            throw new ConditionalRequestsUnsupportedException(status, key);
        }
        // Some providers answer If-None-Match: * on an existing object with 409 Conflict.
        if (status == 409 && condition.IfNoneMatchAny)
            throw new PreconditionFailedException(key);
        await EnsureSuccessAsync(resp, key, "PUT", ct);
        return ReadETag(resp);
    }


    /// <summary>Conditional PUT streamed from a local file (UNSIGNED-PAYLOAD, like the plain file put).</summary>
    public async Task<string?> PutObjectConditionalFromFileAsync(string key, string sourceFilePath, PutCondition condition, CancellationToken ct = default)
    {
        if (!condition.IsConditional || _conditionalUnsupported)
        {
            if (!condition.IsConditional)
            {
                await PutObjectAsync(key, sourceFilePath, ct).ConfigureAwait(false);
                return null;
            }
            return await ConditionalPut.HeadCompareThenPutFromFileAsync(this, key, sourceFilePath, condition, ct).ConfigureAwait(false);
        }

        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        if (condition.IfNoneMatchAny)
            extra["If-None-Match"] = "*";
        else
            extra["If-Match"] = "\"" + ConditionalPut.NormalizeETag(condition.IfMatchETag) + "\"";

        var info = new FileInfo(sourceFilePath);
        if (ShouldUseMultipart(info.Length))
            return await MultipartPutFromFileAsync(key, sourceFilePath, info.Length, condition, ct).ConfigureAwait(false);
        var (resp, retried) = await SendFilePutWithRetryAsync(key, sourceFilePath, info.Length, extra, ct).ConfigureAwait(false);
        using (resp)
        {
        var status = (int)resp.StatusCode;
        if (status == 412)
        {
            if (retried && condition.IfNoneMatchAny && await StoredByEarlierAttemptAsync(key, info.Length, ct).ConfigureAwait(false))
                return await CurrentETagOrNullAsync(key, ct).ConfigureAwait(false);
            throw new PreconditionFailedException(key);
        }
        if (status == 501 || ((status == 400 || status == 405) && await MentionsPreconditionHeaderAsync(resp, ct).ConfigureAwait(false)))
        {
            _conditionalUnsupported = true;
            throw new ConditionalRequestsUnsupportedException(status, key);
        }
        if (status == 409 && condition.IfNoneMatchAny)
        {
            if (retried && await StoredByEarlierAttemptAsync(key, info.Length, ct).ConfigureAwait(false))
                return await CurrentETagOrNullAsync(key, ct).ConfigureAwait(false);
            throw new PreconditionFailedException(key);
        }
        await EnsureSuccessAsync(resp, key, "PUT", ct).ConfigureAwait(false);
        return ReadETag(resp);
        }
    }

    /// <summary>Attempts for a streamed file PUT that fails with a transient network error (first try + retries).</summary>
    public static int FilePutMaxAttempts { get; set; } = 4;
    /// <summary>Base delay before a retry; doubled after each failed attempt.</summary>
    public static TimeSpan FilePutRetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Sends a streamed file PUT, retrying from byte 0 of the file when the connection fails while the
    /// body is being copied ("Error while copying content to a stream": TCP reset, a pooled connection
    /// the server or a proxy closed, a dropped link). Each attempt opens the file again, so the body
    /// starts at byte 0, and uses a fresh connection without Expect: 100-continue.
    /// A retry after a failed attempt may find that the first attempt actually landed: with
    /// If-None-Match: * the server then answers 412 although this upload stored the object, so a 412
    /// on a retried create is accepted when the stored object has the same size as the file.
    /// </summary>
    private async Task<(HttpResponseMessage Resp, bool RetriedCreate)> SendFilePutWithRetryAsync(
        string key, string sourceFilePath, long length, IReadOnlyDictionary<string, string>? extraHeaders, CancellationToken ct)
    {
        var attempts = Math.Max(1, FilePutMaxAttempts);
        for (var attempt = 1; ; attempt++)
        {
            Stream stream = TransferProgress.Track(File.OpenRead(sourceFilePath), TransferPhase.UploadRead);
            using var req = BuildSignedRequest(HttpMethod.Put, key, query: null, payloadHash: "UNSIGNED-PAYLOAD", extraHeaders: extraHeaders);
            ProxyHttp.MarkStreamingUpload(req);
            req.Headers.ExpectContinue = false;
            req.Headers.ConnectionClose = true;
            req.Content = new StreamContent(stream);
            req.Content.Headers.ContentLength = length;
            try
            {
                var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                return (resp, attempt > 1);
            }
            catch (Exception ex) when (IsTransientUploadFailure(ex, ct))
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                if (attempt >= attempts)
                {
                    AppLog.Error($"S3 upload failed after {attempt} attempts ({length} bytes) key={key}", ex);
                    throw DescribeUploadFailure(ex, attempt);
                }
                AppLog.Warn($"S3 upload attempt {attempt}/{attempts} failed ({length} bytes), retrying from byte 0, key={key}: {AppLog.Describe(ex)}");
                TransferProgress.ResetUploadBytes();
                var delay = TimeSpan.FromMilliseconds(FilePutRetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                TransferProgress.BeginServerWait();
            }
        }
    }

    private static bool IsTransientUploadFailure(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        var transient = false;
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            // Stall watchdog or caller cancellation: never retry.
            if (e is OperationCanceledException) return false;
            if (e is HttpRequestException or IOException or System.Net.Sockets.SocketException)
                transient = true;
        }
        return transient;
    }

    /// <summary>HttpRequestException carrying the whole inner-exception chain, so the cause is visible.</summary>
    private static HttpRequestException DescribeUploadFailure(Exception ex, int attempts)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            var m = e.Message?.Trim();
            if (!string.IsNullOrEmpty(m) && !parts.Contains(m))
                parts.Add(m);
        }
        return new HttpRequestException($"upload failed after {attempts} attempts: " + string.Join(" -> ", parts), ex);
    }

    /// <summary>True when a 412 on a retried create-only PUT is our own earlier attempt: same stored size.</summary>
    private async Task<bool> StoredByEarlierAttemptAsync(string key, long length, CancellationToken ct)
    {
        try
        {
            var head = await HeadObjectAsync(key, ct).ConfigureAwait(false);
            return head.Size == length;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return false;
        }
    }

    private async Task<string?> CurrentETagOrNullAsync(string key, CancellationToken ct)
    {
        try { return (await HeadObjectAsync(key, ct).ConfigureAwait(false)).ETag; }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static async Task<bool> MentionsPreconditionHeaderAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        string body;
        try { body = await resp.Content.ReadAsStringAsync(ct); }
        catch { return true; }
        if (string.IsNullOrWhiteSpace(body)) return true;
        return body.Contains("If-Match", StringComparison.OrdinalIgnoreCase)
            || body.Contains("If-None-Match", StringComparison.OrdinalIgnoreCase)
            || body.Contains("NotImplemented", StringComparison.OrdinalIgnoreCase)
            || body.Contains("conditional", StringComparison.OrdinalIgnoreCase)
            || body.Contains("not implemented", StringComparison.OrdinalIgnoreCase)
            || body.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || body.Contains("unsupported", StringComparison.OrdinalIgnoreCase);
    }

    public async Task GetObjectAsync(string key, string destinationPath, CancellationToken ct = default)
    {
        var data = await GetObjectAsync(key, ct);
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(destinationPath, data, ct);
    }

    public async Task<ListedObject> HeadObjectAsync(string key, CancellationToken ct = default)
    {
        using var req = BuildSignedRequest(HttpMethod.Head, key, query: null);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new ObjectNotFoundException(key);
        await EnsureSuccessAsync(resp, key, "HEAD", ct);
        ThrowIfWebPage(resp, ReadOnlySpan<byte>.Empty);
        var len = resp.Content.Headers.ContentLength ?? 0;
        var eTag = resp.Headers.ETag?.Tag?.Trim('"')
            ?? (resp.Headers.TryGetValues("ETag", out var vals) ? vals.FirstOrDefault()?.Trim('"') : null);
        return new ListedObject { Key = key, Size = len, ETag = eTag };
    }

    public async Task<PrefixListing> ListImmediateAsync(string prefix, CancellationToken ct = default)
    {
        var objects = new List<ListedObject>();
        var common = new List<string>();
        string? token = null;

        do
        {
            var query = new List<KeyValuePair<string, string>>
            {
                new("list-type", "2"),
                new("delimiter", "/"),
                new("prefix", prefix),
            };
            if (token is not null)
                query.Add(new("continuation-token", token));

            using var req = BuildSignedRequest(HttpMethod.Get, key: "", query);
            using var resp = await _http.SendAsync(req, ct);
            await EnsureSuccessAsync(resp, prefix, "GET", ct);
            var body = await resp.Content.ReadAsByteArrayAsync(ct);
            ThrowIfWebPage(resp, body);
            var parsed = ListObjectsParser.Parse(body);
            objects.AddRange(parsed.Listing.Objects);
            common.AddRange(parsed.Listing.CommonPrefixes);
            token = parsed.IsTruncated ? parsed.NextContinuationToken : null;
        } while (token is not null);

        return new PrefixListing { Objects = objects, CommonPrefixes = common };
    }

    public async Task PutObjectAsync(string key, byte[] data, CancellationToken ct = default)
    {
        var hash = SigV4.Hex(SHA256.HashData(data));
        using var req = BuildSignedRequest(HttpMethod.Put, key, query: null, payloadHash: hash);
        req.Content = new ByteArrayContent(data);
        req.Content.Headers.ContentLength = data.Length;
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, key, "PUT", ct);
    }

    public async Task PutObjectAsync(string key, string sourceFilePath, CancellationToken ct = default)
    {
        // UNSIGNED-PAYLOAD streaming put (no full-file SHA256).
        var info = new FileInfo(sourceFilePath);
        if (ShouldUseMultipart(info.Length))
        {
            await MultipartPutFromFileAsync(key, sourceFilePath, info.Length, default, ct).ConfigureAwait(false);
            return;
        }
        var (resp, _) = await SendFilePutWithRetryAsync(key, sourceFilePath, info.Length, extraHeaders: null, ct).ConfigureAwait(false);
        using (resp)
            await EnsureSuccessAsync(resp, key, "PUT", ct).ConfigureAwait(false);
    }

    public async Task DeleteObjectAsync(string key, CancellationToken ct = default)
    {
        using var req = BuildSignedRequest(HttpMethod.Delete, key, query: null);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, key, "DELETE", ct);
    }

    private HttpRequestMessage BuildSignedRequest(
        HttpMethod method,
        string key,
        List<KeyValuePair<string, string>>? query,
        string payloadHash = SigV4.EmptyPayloadSha256,
        DateTimeOffset? now = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var uri = BuildUri(key, query);
        var headers = SigV4.Sign(
            method,
            uri,
            new SigV4.Credentials
            {
                AccessKey = _settings.AccessKey,
                SecretKey = _settings.SecretKey,
                Region = _settings.Region,
            },
            payloadHash,
            now,
            extraHeaders);

        var req = new HttpRequestMessage(method, uri);
        foreach (var (name, value) in headers)
        {
            if (name.Equals("host", StringComparison.OrdinalIgnoreCase))
                continue; // HttpClient sets Host from URI
            req.Headers.TryAddWithoutValidation(name, value);
        }
        return req;
    }

    private Uri BuildUri(string key, List<KeyValuePair<string, string>>? query)
    {
        var builder = new UriBuilder(_settings.Endpoint);
        if (_settings.PathStyle)
        {
            var path = "/" + _settings.Bucket + (string.IsNullOrEmpty(key) ? "/" : "/" + key);
            builder.Path = path;
        }
        else
        {
            builder.Host = _settings.Bucket + "." + _settings.Endpoint.Host;
            builder.Path = string.IsNullOrEmpty(key) ? "/" : "/" + key;
        }

        if (query is { Count: > 0 })
            builder.Query = SigV4.CanonicalQueryString(query);

        return builder.Uri;
    }

    /// <summary>A 2xx/3xx that is an HTML page (or a redirect) is not S3: say so instead of a parse error.</summary>
    private static void ThrowIfWebPage(HttpResponseMessage resp, ReadOnlySpan<byte> body)
    {
        var status = (int)resp.StatusCode;
        var contentType = resp.Content.Headers.ContentType?.MediaType;
        if (S3ResponseCheck.IsWebPage(status, contentType, body))
            throw new S3WebPageException(status);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, string key, string method, CancellationToken ct)
    {
        if ((int)resp.StatusCode is >= 200 and <= 299)
            return;
        if (S3ResponseCheck.IsRedirect((int)resp.StatusCode))
            throw new S3WebPageException((int)resp.StatusCode);

        var detail = "";
        try { detail = await resp.Content.ReadAsStringAsync(ct); }
        catch { /* ignore */ }
        if (detail.Length > 4096) detail = detail[..4096];
        var body = S3ErrorBody.Parse(detail);

        // 404 is "object missing" unless S3 says the bucket itself is missing (1.2.2 parity).
        if (resp.StatusCode == HttpStatusCode.NotFound && body?.Code is not ("NoSuchBucket" or "InvalidBucketName"))
            throw new ObjectNotFoundException(key);

        throw new S3HttpException((int)resp.StatusCode, method, key, body);
    }

    public void Dispose()
    {
        try { _settings.ClearSecretKey(); } catch { /* ignore */ }
        if (_ownsHttp)
            _http.Dispose();
    }
}

/// <summary>Back-compat alias used by early scaffold docs.</summary>
public sealed class S3Client : IDisposable
{
    private readonly S3ObjectStore _store;
    private readonly S3Settings _settings;

    public Uri Endpoint => _settings.Endpoint;
    public string Region => _settings.Region;
    public string Bucket => _settings.Bucket;

    public S3Client(string endpoint, string region, string bucket, string accessKey, string secretKey, bool pathStyle = true)
    {
        _settings = S3Settings.From(endpoint, region, bucket, accessKey, secretKey, pathStyle);
        _store = new S3ObjectStore(_settings);
    }

    public S3ObjectStore Store => _store;

    public Task EnsureReachableAsync(CancellationToken ct = default)
        => _store.ListImmediateAsync("", ct);

    public void Dispose() => _store.Dispose();
}
