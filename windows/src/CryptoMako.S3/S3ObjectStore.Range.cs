using System.Globalization;
using System.Net;
using CryptoMako.Vault;

namespace CryptoMako.S3;

public sealed partial class S3ObjectStore
{
    /// <summary>
    /// Ranged GET (<c>Range: bytes=offset-(offset+length-1)</c>, signed with SigV4 like every other header).
    /// The body is streamed with <see cref="HttpCompletionOption.ResponseHeadersRead"/> straight into the
    /// result buffer, so HttpClient's 2 GiB response buffer limit never applies and memory stays bounded by
    /// the requested range. Handles 206 Partial Content (parses <c>Content-Range</c> for the total size),
    /// 200 OK (server ignored Range: skip to <paramref name="offset"/> while streaming, keep
    /// <paramref name="length"/> bytes), and 416 Range Not Satisfiable (empty data, total from
    /// <c>Content-Range: bytes */total</c> when present).
    /// </summary>
    public async Task<ObjectRangeResult> GetObjectRangeAsync(string key, long offset, long length, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(length), "range too large for one buffer");

        // A zero-length range has no valid HTTP byte range; answer locally.
        if (length == 0)
        {
            try
            {
                var head = await HeadObjectAsync(key, ct).ConfigureAwait(false);
                return new ObjectRangeResult(Array.Empty<byte>(), head.Size, head.ETag);
            }
            catch (ObjectNotFoundException)
            {
                throw;
            }
        }

        var end = offset > long.MaxValue - (length - 1) ? long.MaxValue : offset + length - 1;
        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Range"] = "bytes=" + offset.ToString(CultureInfo.InvariantCulture) + "-" + end.ToString(CultureInfo.InvariantCulture),
        };
        using var req = BuildSignedRequest(HttpMethod.Get, key, query: null, extraHeaders: extra);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var etag = ReadETag(resp);

        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            long? total416 = null;
            if (TryParseContentRange(resp, out _, out _, out var t416))
                total416 = t416;
            if (total416 is null)
            {
                try { total416 = (await HeadObjectAsync(key, ct).ConfigureAwait(false)).Size; }
                catch (ObjectNotFoundException) { /* object vanished; leave unknown */ }
            }
            return new ObjectRangeResult(Array.Empty<byte>(), total416, etag);
        }

        if (resp.StatusCode == HttpStatusCode.NotFound)
            await EnsureSuccessAsync(resp, key, "GET", ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, key, "GET", ct).ConfigureAwait(false);

        await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.PartialContent)
        {
            long? total = null;
            long start = offset;
            if (TryParseContentRange(resp, out var rs, out _, out var t))
            {
                total = t;
                if (rs >= 0) start = rs;
            }
            total ??= resp.Content.Headers.ContentLength is long cl ? checked(start + cl) : null;

            // Server answered with a different start than asked: treat defensively by skipping.
            var want = (int)length;
            if (total is long known && start < known)
                want = (int)Math.Min(length, known - start);
            var buf = new byte[Math.Max(want, 0)];
            var got = await ReadUpToAsync(body, buf, ct).ConfigureAwait(false);
            if (start != offset)
            {
                // Unexpected: the returned range starts elsewhere. Only usable if it starts before offset.
                if (start > offset)
                    throw new ObjectStoreException($"ranged GET returned unexpected Content-Range start {start} for offset {offset}: {key}");
                var skip = offset - start;
                if (skip >= got)
                    return new ObjectRangeResult(Array.Empty<byte>(), total, etag);
                got -= (int)skip;
                Buffer.BlockCopy(buf, (int)skip, buf, 0, got);
            }
            ThrowIfWebPage(resp, buf.AsSpan(0, Math.Min(got, 512)));
            return new ObjectRangeResult(Trim(buf, got), total, etag);
        }

        // 200 OK: the server ignored Range and sent the whole object. Stream through it.
        var fullLength = resp.Content.Headers.ContentLength;
        var skipped = 0L;
        var scratch = new byte[64 * 1024];
        while (skipped < offset)
        {
            var n = await body.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, offset - skipped)), ct).ConfigureAwait(false);
            if (n == 0)
                return new ObjectRangeResult(Array.Empty<byte>(), fullLength ?? skipped, etag);
            skipped += n;
        }
        var outBuf = new byte[(int)length];
        var read = await ReadUpToAsync(body, outBuf, ct).ConfigureAwait(false);
        ThrowIfWebPage(resp, outBuf.AsSpan(0, Math.Min(read, 512)));
        if (fullLength is null && read < outBuf.Length)
            fullLength = offset + read; // EOF reached: size known
        return new ObjectRangeResult(Trim(outBuf, read), fullLength, etag);
    }

    private static byte[] Trim(byte[] buf, int got)
    {
        if (got == buf.Length) return buf;
        var trimmed = new byte[got];
        Buffer.BlockCopy(buf, 0, trimmed, 0, got);
        return trimmed;
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var got = 0;
        while (got < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(got, buffer.Length - got), ct).ConfigureAwait(false);
            if (n == 0) break;
            got += n;
        }
        return got;
    }

    /// <summary>Parses <c>Content-Range: bytes start-end/total</c> or <c>bytes */total</c>. Unknown parts are -1 / null.</summary>
    internal static bool TryParseContentRange(HttpResponseMessage resp, out long start, out long end, out long? total)
    {
        start = -1;
        end = -1;
        total = null;
        if (!resp.Content.Headers.TryGetValues("Content-Range", out var values))
            return false;
        var raw = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(raw))
            return false;
        if (raw.StartsWith("bytes", StringComparison.OrdinalIgnoreCase))
            raw = raw[5..].Trim();
        var slash = raw.IndexOf('/');
        if (slash < 0)
            return false;
        var range = raw[..slash].Trim();
        var totalPart = raw[(slash + 1)..].Trim();
        if (totalPart != "*" && long.TryParse(totalPart, NumberStyles.None, CultureInfo.InvariantCulture, out var t))
            total = t;
        if (range == "*")
            return true;
        var dash = range.IndexOf('-');
        if (dash <= 0)
            return false;
        if (!long.TryParse(range[..dash].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out start))
            return false;
        if (!long.TryParse(range[(dash + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out end))
            end = -1;
        return true;
    }
}
