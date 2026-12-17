namespace CryptoMako.Vault;

/// <summary>
/// Blob store used by the vault layer. Durable success = remote put/delete ACK on S3;
/// <see cref="DirectoryObjectStore"/> is for --local / tests only.
/// </summary>
public interface IObjectStore
{
    Task<byte[]> GetObjectAsync(string key, CancellationToken ct = default);
    Task GetObjectAsync(string key, string destinationPath, CancellationToken ct = default);
    Task<ListedObject> HeadObjectAsync(string key, CancellationToken ct = default);
    Task<PrefixListing> ListImmediateAsync(string prefix, CancellationToken ct = default);
    Task PutObjectAsync(string key, byte[] data, CancellationToken ct = default);
    Task PutObjectAsync(string key, string sourceFilePath, CancellationToken ct = default);
    Task DeleteObjectAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Ranged GET: up to <paramref name="length"/> bytes starting at <paramref name="offset"/>, without
    /// downloading the whole object (WinFsp Phase 1: streaming reads of files over 2 GiB).
    /// Returns fewer bytes at the end of the object, and empty data when <paramref name="offset"/> is at or
    /// past the end. The default downloads the whole object and slices it; S3 and directory stores override
    /// it with real range reads.
    /// </summary>
    async Task<ObjectRangeResult> GetObjectRangeAsync(string key, long offset, long length, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var all = await GetObjectAsync(key, ct).ConfigureAwait(false);
        return ObjectRangeResult.Slice(all, all.LongLength, offset, length, etag: null);
    }


    /// <summary>
    /// Conditional PUT of the contents of a local file, streamed (bounded memory, files over 2 GiB).
    /// The default reads the file into memory; S3 and directory stores override it with a streaming copy.
    /// </summary>
    async Task<string?> PutObjectConditionalFromFileAsync(string key, string sourceFilePath, PutCondition condition, CancellationToken ct = default)
    {
        var data = await File.ReadAllBytesAsync(sourceFilePath, ct).ConfigureAwait(false);
        if (!condition.IsConditional)
        {
            await PutObjectAsync(key, data, ct).ConfigureAwait(false);
            return null;
        }
        return await PutObjectConditionalAsync(key, data, condition, ct).ConfigureAwait(false);
    }    /// <summary>GET that also returns the object's ETag, so overwrites can send If-Match with it.</summary>
    async Task<DownloadedObject> GetObjectWithETagAsync(string key, CancellationToken ct = default)
    {
        var data = await GetObjectAsync(key, ct).ConfigureAwait(false);
        string? etag = null;
        try { etag = (await HeadObjectAsync(key, ct).ConfigureAwait(false)).ETag; }
        catch (ObjectNotFoundException) { /* deleted meanwhile */ }
        return new DownloadedObject(data, etag);
    }

    /// <summary>
    /// Conditional PUT. The default implementation (stores without conditional headers, e.g. test
    /// wrappers) emulates it with a HEAD right before the PUT and an ETag comparison.
    /// Throws <see cref="PreconditionFailedException"/> when the condition does not hold.
    /// </summary>
    Task<string?> PutObjectConditionalAsync(string key, byte[] data, PutCondition condition, CancellationToken ct = default)
        => ConditionalPut.HeadCompareThenPutAsync(this, key, data, condition, ct);
}

/// <summary>Precondition for a conditional PUT: If-Match &lt;etag&gt; (overwrite) or If-None-Match: * (create).</summary>
public readonly record struct PutCondition(string? IfMatchETag, bool IfNoneMatchAny)
{
    public static PutCondition IfMatch(string etag) => new(etag, false);
    public static PutCondition CreateOnly => new(null, true);
    /// <summary>No precondition (an existing file whose ETag cannot be learned).</summary>
    public static PutCondition Unconditional => new(null, false);
    public bool IsConditional => IfNoneMatchAny || IfMatchETag is not null;
}

public sealed record DownloadedObject(byte[] Data, string? ETag);

/// <summary>The server refused a conditional write (HTTP 412): the object changed or already exists.</summary>
public sealed class PreconditionFailedException : ObjectStoreException
{
    public string Key { get; }
    public PreconditionFailedException(string key) : base($"precondition failed (HTTP 412): {key}") => Key = key;
}

/// <summary>The provider rejected the conditional header itself (e.g. 501 NotImplemented, 400).</summary>
public sealed class ConditionalRequestsUnsupportedException : ObjectStoreException
{
    public int Status { get; }
    public ConditionalRequestsUnsupportedException(int status, string key)
        : base($"conditional requests not supported (HTTP {status}): {key}") => Status = status;
}

public static class ConditionalPut
{
    /// <summary>Normalizes an ETag for comparison: trims quotes and a weak prefix.</summary>
    public static string? NormalizeETag(string? etag)
    {
        if (string.IsNullOrWhiteSpace(etag)) return null;
        var e = etag.Trim();
        if (e.StartsWith("W/", StringComparison.Ordinal)) e = e[2..];
        return e.Trim('"');
    }

    public static bool SameETag(string? a, string? b)
    {
        var na = NormalizeETag(a);
        var nb = NormalizeETag(b);
        return na is not null && nb is not null && string.Equals(na, nb, StringComparison.Ordinal);
    }

    /// <summary>Fallback for providers without conditional headers: HEAD, compare, then unconditional PUT.</summary>
    public static async Task<string?> HeadCompareThenPutAsync(
        IObjectStore store, string key, byte[] data, PutCondition condition, CancellationToken ct = default)
    {
        ListedObject? head = null;
        try { head = await store.HeadObjectAsync(key, ct).ConfigureAwait(false); }
        catch (ObjectNotFoundException) { }

        if (condition.IfNoneMatchAny && head is not null)
            throw new PreconditionFailedException(key);
        if (condition.IfMatchETag is not null && (head is null || !SameETag(head.ETag, condition.IfMatchETag)))
            throw new PreconditionFailedException(key);

        await store.PutObjectAsync(key, data, ct).ConfigureAwait(false);
        try { return (await store.HeadObjectAsync(key, ct).ConfigureAwait(false)).ETag; }
        catch (ObjectNotFoundException) { return null; }
    }
    /// <summary>File-streamed form of <see cref="HeadCompareThenPutAsync"/>.</summary>
    public static async Task<string?> HeadCompareThenPutFromFileAsync(
        IObjectStore store, string key, string sourceFilePath, PutCondition condition, CancellationToken ct = default)
    {
        ListedObject? head = null;
        try { head = await store.HeadObjectAsync(key, ct).ConfigureAwait(false); }
        catch (ObjectNotFoundException) { }

        if (condition.IfNoneMatchAny && head is not null)
            throw new PreconditionFailedException(key);
        if (condition.IfMatchETag is not null && (head is null || !SameETag(head.ETag, condition.IfMatchETag)))
            throw new PreconditionFailedException(key);

        await store.PutObjectAsync(key, sourceFilePath, ct).ConfigureAwait(false);
        try { return (await store.HeadObjectAsync(key, ct).ConfigureAwait(false)).ETag; }
        catch (ObjectNotFoundException) { return null; }
    }
}

public sealed class PrefixListing
{
    public List<ListedObject> Objects { get; init; } = new();
    public List<string> CommonPrefixes { get; init; } = new();
}

public sealed class ListedObject
{
    public required string Key { get; init; }
    public long Size { get; init; }
    public string? ETag { get; init; }
}

public class ObjectStoreException : Exception
{
    public ObjectStoreException(string message) : base(message) { }
    public ObjectStoreException(string message, Exception inner) : base(message, inner) { }
}

public sealed class ObjectNotFoundException : ObjectStoreException
{
    public string Key { get; }
    public ObjectNotFoundException(string key) : base($"object not found: {key}") => Key = key;
}

/// <summary>Result of a ranged GET. <see cref="TotalLength"/> is the full object size when the store reports it.</summary>
public sealed record ObjectRangeResult(byte[] Data, long? TotalLength, string? ETag)
{
    /// <summary>Slices <paramref name="all"/> (the whole object) to [offset, offset+length), clamped to the end.</summary>
    public static ObjectRangeResult Slice(byte[] all, long totalLength, long offset, long length, string? etag)
    {
        if (length == 0 || offset >= totalLength)
            return new ObjectRangeResult(Array.Empty<byte>(), totalLength, etag);
        var take = (int)Math.Min(length, totalLength - offset);
        var data = new byte[take];
        Buffer.BlockCopy(all, checked((int)offset), data, 0, take);
        return new ObjectRangeResult(data, totalLength, etag);
    }
}
