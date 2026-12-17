using System.Security.Cryptography;

namespace CryptoMako.Vault;

/// <summary>
/// Random-access, read-only view of one decrypted vault file (WinFsp Phase 1). Reads only the
/// Cryptomator 32 KiB chunks that cover the requested range (HTTP Range on S3), keeps decrypted
/// chunks in a bounded in-memory LRU cache, and never writes plaintext to disk.
/// </summary>
public interface IVaultFileReader : IDisposable
{
    /// <summary>Cleartext size of the file in bytes.</summary>
    long CleartextLength { get; }

    /// <summary>
    /// Copies up to <c>buffer.Length</c> cleartext bytes starting at <paramref name="offset"/> into
    /// <paramref name="buffer"/>. Returns the number of bytes read, or 0 at/past end of file.
    /// </summary>
    ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct = default);
}

/// <summary>Cryptomator format-8 offset math, all in <see cref="long"/> (safe far beyond 4 GiB).</summary>
public static class VaultChunkMath
{
    public const int CleartextChunkSize = Cryptor.CleartextChunkSize;
    public const int CiphertextChunkSize = Cryptor.CiphertextChunkSize;
    public const int HeaderSize = Cryptor.FileHeaderSize;

    /// <summary>Index of the chunk that holds cleartext byte <paramref name="cleartextOffset"/>.</summary>
    public static long ChunkIndexOf(long cleartextOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cleartextOffset);
        return cleartextOffset / CleartextChunkSize;
    }

    /// <summary>Ciphertext offset where chunk <paramref name="chunkIndex"/> starts (header is 68 bytes).</summary>
    public static long CiphertextOffsetOfChunk(long chunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chunkIndex);
        return checked(HeaderSize + chunkIndex * CiphertextChunkSize);
    }

    /// <summary>Number of chunks in a file with <paramref name="cleartextLength"/> bytes (0 for an empty file).</summary>
    public static long ChunkCount(long cleartextLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cleartextLength);
        return (cleartextLength + CleartextChunkSize - 1) / CleartextChunkSize;
    }

    /// <summary>Cleartext length implied by a format-8 ciphertext length.</summary>
    public static long CleartextLengthFromCiphertextLength(long ciphertextLength)
        => Cryptor.EstimateCleartextSize(ciphertextLength);
}

internal sealed class VaultFileReader : IVaultFileReader
{
    public const int DefaultCacheBytes = 32 * 1024 * 1024;
    public const int DefaultReadAheadChunks = 4;

    private readonly IObjectStore _store;
    private readonly string _key;
    private readonly Cryptor _cryptor;
    private readonly byte[] _fileKey;
    private readonly byte[] _headerNonce;
    private readonly long _ciphertextLength;
    private readonly int _cacheCapacityChunks;
    private readonly int _readAheadChunks;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<long, LinkedListNode<CacheEntry>> _cache = new();
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _lastReadEnd = -1;
    private long _sequentialRun;
    private bool _disposed;

    private sealed record CacheEntry(long Index, byte[] Plain);

    // Test observability.
    internal int RangeRequests { get; private set; }
    internal int CacheHits { get; private set; }
    internal int CacheMisses { get; private set; }
    internal int CachedChunks { get { lock (_cache) return _cache.Count; } }
    internal int CacheCapacityChunks => _cacheCapacityChunks;
    internal ReadOnlyMemory<byte> FileKeyForTests => _fileKey;
    internal ReadOnlyMemory<byte> HeaderNonceForTests => _headerNonce;
    internal IReadOnlyList<byte[]> CachedPlaintextsForTests { get { lock (_cache) return _cache.Values.Select(n => n.Value.Plain).ToList(); } }

    private VaultFileReader(IObjectStore store, string key, Cryptor cryptor, byte[] fileKey, byte[] headerNonce,
        long ciphertextLength, long cleartextLength, int cacheBytes, int readAheadChunks)
    {
        _store = store;
        _key = key;
        _cryptor = cryptor;
        _fileKey = fileKey;
        _headerNonce = headerNonce;
        _ciphertextLength = ciphertextLength;
        CleartextLength = cleartextLength;
        _cacheCapacityChunks = Math.Max(1, cacheBytes / Cryptor.CleartextChunkSize);
        _readAheadChunks = Math.Max(0, readAheadChunks);
    }

    public long CleartextLength { get; }

    internal static async Task<VaultFileReader> OpenAsync(IObjectStore store, string ciphertextKey, Cryptor cryptor,
        int cacheBytes = DefaultCacheBytes, int readAheadChunks = DefaultReadAheadChunks, CancellationToken ct = default)
    {
        var header = await store.GetObjectRangeAsync(ciphertextKey, 0, Cryptor.FileHeaderSize, ct).ConfigureAwait(false);
        if (header.Data.Length < Cryptor.FileHeaderSize)
        {
            if (header.TotalLength is null && header.Data.Length == 0)
            {
                // Could also be a missing object reported oddly; confirm with HEAD (throws if missing).
                await store.HeadObjectAsync(ciphertextKey, ct).ConfigureAwait(false);
            }
            throw new CryptographicException("ciphertext shorter than file header");
        }

        long? total = header.TotalLength;
        if (total is null)
            total = (await store.HeadObjectAsync(ciphertextKey, ct).ConfigureAwait(false)).Size;
        var ciphertextLength = total.Value;
        if (ciphertextLength < Cryptor.FileHeaderSize)
            throw new CryptographicException("ciphertext shorter than file header");

        var (fileKey, headerNonce) = cryptor.DecryptFileHeader(header.Data);
        try
        {
            var cleartextLength = VaultChunkMath.CleartextLengthFromCiphertextLength(ciphertextLength);
            return new VaultFileReader(store, ciphertextKey, cryptor, fileKey, headerNonce, ciphertextLength,
                cleartextLength, cacheBytes, readAheadChunks);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(fileKey);
            CryptographicOperations.ZeroMemory(headerNonce);
            throw;
        }
    }

    public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (buffer.Length == 0 || offset >= CleartextLength)
            return 0;

        var want = (int)Math.Min(buffer.Length, CleartextLength - offset);
        var first = VaultChunkMath.ChunkIndexOf(offset);
        var last = VaultChunkMath.ChunkIndexOf(offset + want - 1);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sequential = offset == _lastReadEnd || (offset == 0 && _lastReadEnd < 0);
            _sequentialRun = sequential ? _sequentialRun + 1 : 0;
            var ahead = sequential && _sequentialRun >= 1 ? _readAheadChunks : 0;
            // Don't prefetch more than the cache can hold.
            ahead = Math.Min(ahead, Math.Max(0, _cacheCapacityChunks - (int)Math.Min(int.MaxValue, last - first + 1)));

            // Read ahead only when the requested chunks are not already cached, so sequential reads
            // fetch a window once instead of sliding it (and re-requesting) on every call.
            if (ahead > 0 && AllCached(first, last))
                ahead = 0;
            await EnsureChunksAsync(first, last, ahead, ct).ConfigureAwait(false);

            var copied = 0;
            for (var idx = first; idx <= last; idx++)
            {
                var plain = GetCached(idx) ?? throw new CryptographicException($"chunk {idx} unavailable");
                var chunkStart = idx * Cryptor.CleartextChunkSize;
                var from = (int)Math.Max(0, offset - chunkStart);
                if (from >= plain.Length)
                    break;
                var n = Math.Min(plain.Length - from, want - copied);
                plain.AsMemory(from, n).CopyTo(buffer[copied..]);
                copied += n;
                if (copied >= want)
                    break;
            }
            _lastReadEnd = offset + copied;
            return copied;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads chunks [first, last] plus up to <paramref name="ahead"/> following chunks, batching contiguous misses into one range GET.</summary>
    private async Task EnsureChunksAsync(long first, long last, int ahead, CancellationToken ct)
    {
        var chunkCount = VaultChunkMath.ChunkCount(CleartextLength);
        var end = Math.Min(chunkCount - 1, last + ahead);
        var idx = first;
        while (idx <= end)
        {
            if (GetCached(idx) is not null)
            {
                if (idx <= last) CacheHits++;
                idx++;
                continue;
            }
            var runStart = idx;
            while (idx <= end && GetCached(idx) is null)
            {
                if (idx <= last) CacheMisses++;
                idx++;
            }
            var runEnd = idx - 1;
            try
            {
                await FetchRunAsync(runStart, runEnd, ct, last).ConfigureAwait(false);
            }
            catch (Exception ex) when (runStart > last && ex is CryptographicException or IOException)
            {
                // Read-ahead is best effort: a corrupt prefetched chunk is reported when it is actually read.
                break;
            }
        }
    }

    private bool AllCached(long first, long last)
    {
        for (var i = first; i <= last; i++)
            if (GetCached(i) is null)
                return false;
        return true;
    }

    private async Task FetchRunAsync(long runStart, long runEnd, CancellationToken ct, long requiredLast = long.MaxValue)
    {
        var cipherStart = VaultChunkMath.CiphertextOffsetOfChunk(runStart);
        var cipherEnd = Math.Min(_ciphertextLength, VaultChunkMath.CiphertextOffsetOfChunk(runEnd + 1));
        if (cipherEnd <= cipherStart)
            throw new CryptographicException("truncated content chunk");
        var length = cipherEnd - cipherStart;
        RangeRequests++;
        var range = await _store.GetObjectRangeAsync(_key, cipherStart, length, ct).ConfigureAwait(false);
        var data = range.Data;
        if (range.TotalLength is long t && t != _ciphertextLength)
            throw new IOException($"vault file changed while reading: {_key}");

        var pos = 0;
        for (var idx = runStart; idx <= runEnd; idx++)
        {
            var remaining = data.Length - pos;
            if (remaining < Cryptor.NonceLen + Cryptor.TagLen)
                throw new CryptographicException("truncated content chunk");
            var thisLen = (int)Math.Min(remaining, Cryptor.CiphertextChunkSize);
            byte[] plain;
            try
            {
                plain = _cryptor.DecryptChunk(_fileKey, _headerNonce, (ulong)idx, data.AsSpan(pos, thisLen));
            }
            catch (CryptographicException) when (idx > requiredLast)
            {
                return; // prefetched chunk is corrupt; leave it uncached
            }
            pos += thisLen;
            PutCached(idx, plain);
        }
    }

    private byte[]? GetCached(long idx)
    {
        lock (_cache)
        {
            if (!_cache.TryGetValue(idx, out var node))
                return null;
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value.Plain;
        }
    }

    private void PutCached(long idx, byte[] plain)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(idx, out var existing))
            {
                CryptographicOperations.ZeroMemory(plain);
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }
            var node = new LinkedListNode<CacheEntry>(new CacheEntry(idx, plain));
            _lru.AddFirst(node);
            _cache[idx] = node;
            while (_cache.Count > _cacheCapacityChunks && _lru.Last is { } victim)
            {
                _lru.RemoveLast();
                _cache.Remove(victim.Value.Index);
                CryptographicOperations.ZeroMemory(victim.Value.Plain);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_fileKey);
        CryptographicOperations.ZeroMemory(_headerNonce);
        lock (_cache)
        {
            foreach (var node in _cache.Values)
                CryptographicOperations.ZeroMemory(node.Value.Plain);
            _cache.Clear();
            _lru.Clear();
        }
        _cryptor.Dispose();
    }
}
