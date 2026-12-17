using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using CryptoMako.Vault;

namespace CryptoMako.S3;

/// <summary>
/// Multipart upload for large streamed file PUTs.
///
/// 20:23 on 16/12/2026: "sync error: upload failed after 4 attempts: Error while copying content to a
/// stream ... An existing connection was forcibly closed by the remote host." The backup was sending
/// 7-12 GB videos as one single PUT each; TrueNAS closed the connection mid-body, and every retry
/// started the whole multi-GB body again from byte 0, so all 4 attempts failed and the run stopped.
/// Files at or above <see cref="MultipartThresholdBytes"/> now go up as parts of
/// <see cref="MultipartPartSizeBytes"/>; a reset only re-sends the one part that failed.
/// </summary>
public sealed partial class S3ObjectStore
{
    /// <summary>Files this large or larger are uploaded with multipart upload.</summary>
    public static long MultipartThresholdBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Part size (S3 minimum is 5 MiB, maximum 10,000 parts).</summary>
    public static long MultipartPartSizeBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Attempts per part on transient network errors.</summary>
    public static int MultipartPartMaxAttempts { get; set; } = 6;

    private static bool ShouldUseMultipart(long length) => length >= MultipartThresholdBytes;

    private sealed class PartReadStream : Stream
    {
        private readonly FileStream _file;
        private long _remaining;
        public PartReadStream(string path, long offset, long length)
        {
            _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            _file.Position = offset;
            _remaining = length;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var n = _file.Read(buffer, offset, (int)Math.Min(count, _remaining));
            _remaining -= n;
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_remaining <= 0) return 0;
            var n = await _file.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], ct).ConfigureAwait(false);
            _remaining -= n;
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _file.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Uploads <paramref name="sourceFilePath"/> with multipart upload and returns the final ETag.
    /// With a condition, the destination is checked with HEAD right before the parts are sent and
    /// again right before Complete (multipart has no conditional Complete), so the create-only /
    /// If-Match conflict rules of the single PUT still hold; a lost race in that small window is
    /// the same exposure as the HEAD-then-PUT fallback used for providers without conditional writes.
    /// </summary>
    private async Task<string?> MultipartPutFromFileAsync(string key, string sourceFilePath, long length, PutCondition condition, CancellationToken ct)
    {
        if (condition.IsConditional)
            await CheckConditionAsync(key, condition, ct).ConfigureAwait(false);

        var partSize = Math.Max(5L * 1024 * 1024, MultipartPartSizeBytes);
        var partCount = (int)Math.Max(1, (length + partSize - 1) / partSize);
        if (partCount > 10000)
        {
            partSize = (length + 9999) / 10000;
            partCount = (int)((length + partSize - 1) / partSize);
        }

        var uploadId = await CreateMultipartUploadAsync(key, ct).ConfigureAwait(false);
        AppLog.Info($"S3 multipart upload started: {partCount} parts of {partSize / (1024 * 1024)} MiB, {length} bytes, key={key}");
        var etags = new string[partCount];
        var completed = false;
        try
        {
            for (var i = 0; i < partCount; i++)
            {
                var offset = i * partSize;
                var len = Math.Min(partSize, length - offset);
                var started = DateTime.UtcNow;
                etags[i] = await UploadPartWithRetryAsync(key, uploadId, i + 1, sourceFilePath, offset, len, ct).ConfigureAwait(false);
                AppLog.Debug($"S3 multipart part {i + 1}/{partCount} ok ({len} bytes, {(DateTime.UtcNow - started).TotalSeconds:0.0}s) key={key}");
            }

            if (condition.IsConditional)
                await CheckConditionAsync(key, condition, ct).ConfigureAwait(false);

            var etag = await CompleteMultipartUploadAsync(key, uploadId, etags, length, ct).ConfigureAwait(false);
            completed = true;
            AppLog.Info($"S3 multipart upload completed: {partCount} parts, {length} bytes, key={key}");
            TransferProgress.BeginServerWait();
            return etag;
        }
        finally
        {
            if (!completed)
            {
                // Drop only the unfinished upload we just created (its parts); stored objects are untouched.
                try { await AbortMultipartUploadAsync(key, uploadId).ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Warn("S3 multipart abort failed key=" + key, ex); }
            }
        }
    }

    private async Task CheckConditionAsync(string key, PutCondition condition, CancellationToken ct)
    {
        ListedObject? head = null;
        try { head = await HeadObjectAsync(key, ct).ConfigureAwait(false); }
        catch (ObjectNotFoundException) { head = null; }
        if (condition.IfNoneMatchAny)
        {
            if (head is not null) throw new PreconditionFailedException(key);
        }
        else if (condition.IfMatchETag is not null)
        {
            if (head is null) throw new PreconditionFailedException(key);
            var have = ConditionalPut.NormalizeETag(head.ETag ?? "");
            if (!string.Equals(have, ConditionalPut.NormalizeETag(condition.IfMatchETag), StringComparison.Ordinal))
                throw new PreconditionFailedException(key);
        }
    }

    private async Task<string> CreateMultipartUploadAsync(string key, CancellationToken ct)
    {
        var query = new List<KeyValuePair<string, string>> { new("uploads", "") };
        using var req = BuildSignedRequest(HttpMethod.Post, key, query);
        req.Content = new ByteArrayContent(Array.Empty<byte>());
        req.Content.Headers.ContentLength = 0;
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, key, "POST", ct).ConfigureAwait(false);
        var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var id = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "UploadId")?.Value;
        if (string.IsNullOrEmpty(id))
            throw new HttpRequestException("S3 multipart: CreateMultipartUpload returned no UploadId");
        return id;
    }

    private async Task<string> UploadPartWithRetryAsync(string key, string uploadId, int partNumber, string path, long offset, long len, CancellationToken ct)
    {
        var attempts = Math.Max(1, MultipartPartMaxAttempts);
        for (var attempt = 1; ; attempt++)
        {
            Stream raw = new PartReadStream(path, offset, len);
            Stream stream = TransferProgress.Track(raw, TransferPhase.UploadRead);
            var query = new List<KeyValuePair<string, string>>
            {
                new("partNumber", partNumber.ToString(CultureInfo.InvariantCulture)),
                new("uploadId", uploadId),
            };
            using var req = BuildSignedRequest(HttpMethod.Put, key, query, payloadHash: "UNSIGNED-PAYLOAD");
            ProxyHttp.MarkStreamingUpload(req);
            req.Headers.ExpectContinue = false;
            req.Content = new StreamContent(stream);
            req.Content.Headers.ContentLength = len;
            try
            {
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                await EnsureSuccessAsync(resp, key, "PUT", ct).ConfigureAwait(false);
                var etag = ReadETag(resp);
                if (string.IsNullOrEmpty(etag))
                    throw new HttpRequestException($"S3 multipart: part {partNumber} response had no ETag");
                return etag;
            }
            catch (Exception ex) when (IsTransientUploadFailure(ex, ct) && ex is not ObjectStoreException)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                if (attempt >= attempts)
                {
                    AppLog.Error($"S3 multipart part {partNumber} failed after {attempt} attempts key={key}", ex);
                    throw DescribeUploadFailure(ex, attempt);
                }
                AppLog.Warn($"S3 multipart part {partNumber} attempt {attempt}/{attempts} failed, retrying that part only, key={key}: {AppLog.Describe(ex)}");
                // Only this part's bytes are re-sent; subtract them from progress.
                // progress keeps earlier parts; this part's bytes are counted again (small overcount).
                var delay = TimeSpan.FromMilliseconds(FilePutRetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            finally
            {
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task<string?> CompleteMultipartUploadAsync(string key, string uploadId, string[] etags, long length, CancellationToken ct)
    {
        var sb = new StringBuilder("<CompleteMultipartUpload>");
        for (var i = 0; i < etags.Length; i++)
        {
            var e = etags[i].Trim('"');
            sb.Append("<Part><PartNumber>").Append(i + 1).Append("</PartNumber><ETag>&quot;").Append(System.Security.SecurityElement.Escape(e)).Append("&quot;</ETag></Part>");
        }
        sb.Append("</CompleteMultipartUpload>");
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var query = new List<KeyValuePair<string, string>> { new("uploadId", uploadId) };
        for (var attempt = 1; ; attempt++)
        {
            var bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
            using var req = BuildSignedRequest(HttpMethod.Post, key, query, payloadHash: bodyHash);
            req.Content = new ByteArrayContent(body);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            try
            {
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                await EnsureSuccessAsync(resp, key, "POST", ct).ConfigureAwait(false);
                var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                // Complete can return HTTP 200 with an <Error> body.
                if (xml.Contains("<Error", StringComparison.Ordinal))
                {
                    try
                    {
                        var head = await HeadObjectAsync(key, ct).ConfigureAwait(false);
                        if (head.Size == length) return head.ETag;
                    }
                    catch (ObjectNotFoundException) { }
                    throw new HttpRequestException("S3 multipart: CompleteMultipartUpload returned an error: " + xml[..Math.Min(xml.Length, 400)]);
                }
                var etag = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "ETag")?.Value?.Trim('"');
                return etag;
            }
            catch (Exception ex) when (IsTransientUploadFailure(ex, ct) && ex is not ObjectStoreException)
            {
                // The complete may have landed even though the response was lost.
                try
                {
                    var head = await HeadObjectAsync(key, ct).ConfigureAwait(false);
                    if (head.Size == length)
                    {
                        AppLog.Warn($"S3 multipart complete response lost but object is stored ({length} bytes) key={key}");
                        return head.ETag;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                if (attempt >= 3)
                {
                    AppLog.Error("S3 multipart complete failed key=" + key, ex);
                    throw;
                }
                AppLog.Warn($"S3 multipart complete attempt {attempt} failed, retrying key={key}: {AppLog.Describe(ex)}");
                await Task.Delay(TimeSpan.FromMilliseconds(FilePutRetryBaseDelay.TotalMilliseconds * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task AbortMultipartUploadAsync(string key, string uploadId)
    {
        var query = new List<KeyValuePair<string, string>> { new("uploadId", uploadId) };
        using var req = BuildSignedRequest(HttpMethod.Delete, key, query);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        AppLog.Info($"S3 multipart upload aborted after failure (HTTP {(int)resp.StatusCode}) key={key}");
    }
}
