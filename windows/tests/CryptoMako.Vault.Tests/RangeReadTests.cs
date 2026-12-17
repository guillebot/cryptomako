using System.Net;
using System.Security.Cryptography;
using System.Text;
using CryptoMako.S3;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>WinFsp Phase 1: ranged object reads (S3 Range GET, directory store) .</summary>
public class RangeReadStoreTests
{
    private static S3Settings Settings() => S3Settings.From("https://s3.example.test", "us-east-1", "vault", "AKIDEXAMPLE", "secret", pathStyle: true);

    private sealed class RangeFake : HttpMessageHandler
    {
        public byte[] Object = Array.Empty<byte>();
        public bool IgnoreRange;
        public bool NotFound;
        public readonly List<HttpRequestMessage> Requests = new();
        public readonly List<string?> Ranges = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var range = request.Headers.TryGetValues("Range", out var rv) ? rv.First() : null;
            Ranges.Add(range);
            if (request.Method == HttpMethod.Head)
            {
                var h = new HttpResponseMessage(NotFound ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                if (!NotFound) h.Content.Headers.ContentLength = Object.Length;
                h.Headers.TryAddWithoutValidation("ETag", "\"abc\"");
                return Task.FromResult(h);
            }
            if (NotFound)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<Error><Code>NoSuchKey</Code></Error>") });
            if (range is null || IgnoreRange)
            {
                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Object) };
                full.Headers.TryAddWithoutValidation("ETag", "\"abc\"");
                return Task.FromResult(full);
            }
            var spec = range["bytes=".Length..].Split('-');
            var start = long.Parse(spec[0]);
            var end = long.Parse(spec[1]);
            if (start >= Object.Length)
            {
                var r416 = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                r416.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes */{Object.Length}");
                return Task.FromResult(r416);
            }
            end = Math.Min(end, Object.Length - 1);
            var slice = Object[(int)start..(int)(end + 1)];
            var part = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
            part.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {start}-{end}/{Object.Length}");
            part.Headers.TryAddWithoutValidation("ETag", "\"abc\"");
            return Task.FromResult(part);
        }
    }

    private static byte[] Pattern(int n)
    {
        var b = new byte[n];
        for (var i = 0; i < n; i++) b[i] = (byte)(i * 31 + 7);
        return b;
    }

    [Fact]
    public async Task S3_range_header_is_sent_and_covered_by_sigv4_signature()
    {
        var fake = new RangeFake { Object = Pattern(1000) };
        using var store = new S3ObjectStore(Settings(), new HttpClient(fake));
        var r = await store.GetObjectRangeAsync("d/AA/file.c9r", 100, 50);
        Assert.Equal("bytes=100-149", Assert.Single(fake.Ranges));
        var auth = fake.Requests[0].Headers.GetValues("Authorization").Single();
        Assert.Contains("range", auth[auth.IndexOf("SignedHeaders=", StringComparison.Ordinal)..].Split(',')[0]);
        Assert.Equal(fake.Object[100..150], r.Data);
        Assert.Equal(1000, r.TotalLength);
        Assert.Equal("abc", r.ETag);
    }

    [Fact]
    public void SigV4_signature_changes_when_range_header_changes()
    {
        var creds = new SigV4.Credentials { AccessKey = "AKIDEXAMPLE", SecretKey = "secret", Region = "us-east-1" };
        var url = new Uri("https://s3.example.test/vault/k");
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var a = SigV4.Sign(HttpMethod.Get, url, creds, SigV4.EmptyPayloadSha256, now, new Dictionary<string, string> { ["Range"] = "bytes=0-67" });
        var b = SigV4.Sign(HttpMethod.Get, url, creds, SigV4.EmptyPayloadSha256, now, new Dictionary<string, string> { ["Range"] = "bytes=0-68" });
        Assert.Contains("range", a["Authorization"]);
        Assert.NotEqual(a["Authorization"], b["Authorization"]);
    }

    [Fact]
    public async Task S3_206_clamps_at_end_of_object()
    {
        var fake = new RangeFake { Object = Pattern(1000) };
        using var store = new S3ObjectStore(Settings(), new HttpClient(fake));
        var r = await store.GetObjectRangeAsync("k", 990, 100);
        Assert.Equal(fake.Object[990..], r.Data);
        Assert.Equal(1000, r.TotalLength);
    }

    [Fact]
    public async Task S3_200_when_server_ignores_range_skips_to_offset()
    {
        var fake = new RangeFake { Object = Pattern(5000), IgnoreRange = true };
        using var store = new S3ObjectStore(Settings(), new HttpClient(fake));
        var r = await store.GetObjectRangeAsync("k", 4096, 1000);
        Assert.Equal(fake.Object[4096..5000], r.Data);
        Assert.Equal(5000, r.TotalLength);
        var past = await store.GetObjectRangeAsync("k", 6000, 10);
        Assert.Empty(past.Data);
    }

    [Fact]
    public async Task S3_416_returns_empty_with_total_length()
    {
        var fake = new RangeFake { Object = Pattern(300) };
        using var store = new S3ObjectStore(Settings(), new HttpClient(fake));
        var r = await store.GetObjectRangeAsync("k", 300, 10);
        Assert.Empty(r.Data);
        Assert.Equal(300, r.TotalLength);
    }

    [Fact]
    public async Task S3_missing_object_throws_not_found()
    {
        var fake = new RangeFake { NotFound = true };
        using var store = new S3ObjectStore(Settings(), new HttpClient(fake));
        await Assert.ThrowsAsync<ObjectNotFoundException>(() => store.GetObjectRangeAsync("k", 0, 10));
    }

    [Fact]
    public async Task S3_zero_length_range_returns_empty_and_size()
    {
        var fake = new RangeFake { Object = Pattern(300) };
        using var store = new S3ObjectStore(Settings(), new HttpClient(fake));
        var r = await store.GetObjectRangeAsync("k", 10, 0);
        Assert.Empty(r.Data);
        Assert.Equal(300, r.TotalLength);
    }

    [Fact]
    public async Task Directory_store_range_reads_start_middle_end_and_past_eof()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cryptomako-range-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var data = Pattern(1000);
            await File.WriteAllBytesAsync(Path.Combine(dir, "obj.bin"), data);
            var store = new DirectoryObjectStore(dir);

            var start = await store.GetObjectRangeAsync("obj.bin", 0, 10);
            Assert.Equal(data[..10], start.Data);
            Assert.Equal(1000, start.TotalLength);

            var mid = await store.GetObjectRangeAsync("obj.bin", 500, 25);
            Assert.Equal(data[500..525], mid.Data);

            var end = await store.GetObjectRangeAsync("obj.bin", 990, 50);
            Assert.Equal(data[990..], end.Data);

            var past = await store.GetObjectRangeAsync("obj.bin", 1000, 10);
            Assert.Empty(past.Data);
            Assert.Equal(1000, past.TotalLength);

            var zero = await store.GetObjectRangeAsync("obj.bin", 5, 0);
            Assert.Empty(zero.Data);

            await Assert.ThrowsAsync<ObjectNotFoundException>(() => store.GetObjectRangeAsync("missing.bin", 0, 1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetObjectRangeAsync("obj.bin", -1, 1));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

/// <summary>WinFsp Phase 1: chunked streaming reader over Cryptomator format-8 files.</summary>
public class VaultFileReaderTests
{
    private const int Chunk = 32 * 1024;
    private const string Password = "phase1-test-password";

    /// <summary>Counts range requests and optionally hides TotalLength or tampers bytes.</summary>
    private sealed class CountingStore : IObjectStore
    {
        private readonly IObjectStore _inner;
        public int RangeCalls;
        public readonly List<(long Offset, long Length)> Ranges = new();
        public bool HideTotalLength;
        public Func<string, long, byte[], byte[]>? Tamper;

        public CountingStore(IObjectStore inner) => _inner = inner;

        public async Task<ObjectRangeResult> GetObjectRangeAsync(string key, long offset, long length, CancellationToken ct = default)
        {
            RangeCalls++;
            Ranges.Add((offset, length));
            var r = await _inner.GetObjectRangeAsync(key, offset, length, ct).ConfigureAwait(false);
            var data = Tamper is null ? r.Data : Tamper(key, offset, (byte[])r.Data.Clone());
            return new ObjectRangeResult(data, HideTotalLength ? null : r.TotalLength, r.ETag);
        }

        public Task<byte[]> GetObjectAsync(string key, CancellationToken ct = default) => _inner.GetObjectAsync(key, ct);
        public Task GetObjectAsync(string key, string destinationPath, CancellationToken ct = default) => _inner.GetObjectAsync(key, destinationPath, ct);
        public Task<ListedObject> HeadObjectAsync(string key, CancellationToken ct = default) => _inner.HeadObjectAsync(key, ct);
        public Task<PrefixListing> ListImmediateAsync(string prefix, CancellationToken ct = default) => _inner.ListImmediateAsync(prefix, ct);
        public Task PutObjectAsync(string key, byte[] data, CancellationToken ct = default) => _inner.PutObjectAsync(key, data, ct);
        public Task PutObjectAsync(string key, string sourceFilePath, CancellationToken ct = default) => _inner.PutObjectAsync(key, sourceFilePath, ct);
        public Task DeleteObjectAsync(string key, CancellationToken ct = default) => _inner.DeleteObjectAsync(key, ct);
    }

    private sealed class TempVault : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "cryptomako-reader-" + Guid.NewGuid().ToString("N"));
        public VaultSession Session { get; }
        public CountingStore Store { get; }

        public TempVault()
        {
            Directory.CreateDirectory(Dir);
            Session = VaultCreator.CreateAsync(new DirectoryObjectStore(Dir), "", Password, scryptCostParam: 2).GetAwaiter().GetResult();
            Session.Dispose();
            Store = new CountingStore(new DirectoryObjectStore(Dir));
            Session = VaultSession.UnlockAsync(Store, "", Password).GetAwaiter().GetResult();
        }

        public async Task<byte[]> PutAsync(string path, byte[] clear)
        {
            await Session.PutAtCleartextPathAsync(path, clear);
            return clear;
        }

        public void Dispose()
        {
            Session.Dispose();
            try { Directory.Delete(Dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    private static async Task<byte[]> ReadAllAsync(IVaultFileReader reader, int step)
    {
        using var ms = new MemoryStream();
        var buf = new byte[step];
        long off = 0;
        while (true)
        {
            var n = await reader.ReadAsync(off, buf);
            if (n == 0) break;
            ms.Write(buf, 0, n);
            off += n;
        }
        return ms.ToArray();
    }

    private static async Task<byte[]> ReadAtAsync(IVaultFileReader reader, long offset, int count)
    {
        var buf = new byte[count];
        var got = 0;
        while (got < count)
        {
            var n = await reader.ReadAsync(offset + got, buf.AsMemory(got));
            if (n == 0) break;
            got += n;
        }
        return buf[..got];
    }

    [Fact]
    public async Task Reader_matches_CatAsync_for_various_sizes_and_step_sizes()
    {
        using var v = new TempVault();
        foreach (var size in new[] { 1, 100, Chunk - 1, Chunk, Chunk + 1, 3 * Chunk, 3 * Chunk + 12345, 10 * Chunk + 7 })
        {
            var data = RandomBytes(size);
            await v.PutAsync($"/f{size}.bin", data);
            var expected = await v.Session.CatAsync($"/f{size}.bin");
            Assert.Equal(data, expected);
            foreach (var step in new[] { 1, 4096, Chunk, 100_000 })
            {
                if (step == 1 && size > 1000) continue;
                using var reader = await v.Session.OpenReaderAsync($"/f{size}.bin");
                Assert.Equal(size, reader.CleartextLength);
                Assert.Equal(data, await ReadAllAsync(reader, step));
            }
        }
    }

    [Fact]
    public async Task Reader_handles_offset_zero_unaligned_cross_chunk_and_last_partial_chunk()
    {
        using var v = new TempVault();
        var data = RandomBytes(3 * Chunk + 777);
        await v.PutAsync("/a.bin", data);
        using var reader = await v.Session.OpenReaderAsync("/a.bin");

        Assert.Equal(data[..50], await ReadAtAsync(reader, 0, 50));
        Assert.Equal(data[12345..(12345 + 100)], await ReadAtAsync(reader, 12345, 100));
        // Crosses the boundary between chunk 0 and chunk 1.
        Assert.Equal(data[(Chunk - 10)..(Chunk + 10)], await ReadAtAsync(reader, Chunk - 10, 20));
        // Crosses two boundaries.
        Assert.Equal(data[(Chunk - 5)..(2 * Chunk + 5)], await ReadAtAsync(reader, Chunk - 5, Chunk + 10));
        // Last partial chunk.
        Assert.Equal(data[(3 * Chunk + 700)..], await ReadAtAsync(reader, 3 * Chunk + 700, 5000));
        // Read that extends past EOF returns only what exists.
        Assert.Equal(data[(data.Length - 3)..], await ReadAtAsync(reader, data.Length - 3, 100));
    }

    [Fact]
    public async Task Reader_returns_zero_at_and_past_eof_and_for_empty_buffer()
    {
        using var v = new TempVault();
        var data = RandomBytes(Chunk + 5);
        await v.PutAsync("/b.bin", data);
        using var reader = await v.Session.OpenReaderAsync("/b.bin");
        Assert.Equal(0, await reader.ReadAsync(data.Length, new byte[10]));
        Assert.Equal(0, await reader.ReadAsync(data.Length + 1_000_000, new byte[10]));
        Assert.Equal(0, await reader.ReadAsync(0, Memory<byte>.Empty));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await reader.ReadAsync(-1, new byte[1]));
    }

    [Fact]
    public async Task Reader_empty_file_has_zero_length()
    {
        using var v = new TempVault();
        await v.PutAsync("/empty.bin", Array.Empty<byte>());
        using var reader = await v.Session.OpenReaderAsync("/empty.bin");
        Assert.Equal(0, reader.CleartextLength);
        Assert.Equal(0, await reader.ReadAsync(0, new byte[16]));
    }

    [Fact]
    public async Task Reader_works_when_store_does_not_report_total_length()
    {
        using var v = new TempVault();
        var data = RandomBytes(2 * Chunk + 9);
        await v.PutAsync("/c.bin", data);
        v.Store.HideTotalLength = true;
        using var reader = await v.Session.OpenReaderAsync("/c.bin");
        Assert.Equal(data.Length, reader.CleartextLength);
        Assert.Equal(data, await ReadAllAsync(reader, 7000));
    }

    [Fact]
    public async Task Reader_rejects_missing_paths_and_directories()
    {
        using var v = new TempVault();
        await v.Session.EnsureDirectoryPathAsync("/dir");
        await Assert.ThrowsAsync<FileNotFoundException>(() => v.Session.OpenReaderAsync("/nope.bin"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => v.Session.OpenReaderAsync("/dir"));
    }

    [Fact]
    public async Task Reader_fetches_only_needed_chunks_and_serves_repeats_from_cache()
    {
        using var v = new TempVault();
        var data = RandomBytes(10 * Chunk);
        await v.PutAsync("/d.bin", data);
        using var reader = await v.Session.OpenReaderAsync("/d.bin");
        var inner = (VaultFileReader)reader;

        // Random access in the middle (no read-ahead): exactly one chunk range.
        var before = v.Store.RangeCalls;
        Assert.Equal(data[(5 * Chunk + 100)..(5 * Chunk + 200)], await ReadAtAsync(reader, 5 * Chunk + 100, 100));
        Assert.Equal(1, v.Store.RangeCalls - before);
        var chunkReq = v.Store.Ranges[^1];
        Assert.Equal(VaultChunkMath.CiphertextOffsetOfChunk(5), chunkReq.Offset);
        Assert.Equal(VaultChunkMath.CiphertextChunkSize, chunkReq.Length);

        // Same spot again: cache hit, no new request.
        before = v.Store.RangeCalls;
        Assert.Equal(data[(5 * Chunk + 100)..(5 * Chunk + 200)], await ReadAtAsync(reader, 5 * Chunk + 100, 100));
        Assert.Equal(0, v.Store.RangeCalls - before);
        Assert.True(inner.CacheHits > 0);
    }

    [Fact]
    public async Task Reader_sequential_reads_use_bounded_read_ahead()
    {
        using var v = new TempVault();
        var data = RandomBytes(20 * Chunk);
        await v.PutAsync("/e.bin", data);
        var session = v.Session;
        var reader = (VaultFileReader)await session.OpenReaderAsync("/e.bin", VaultFileReader.DefaultCacheBytes, readAheadChunks: 3);
        using (reader)
        {
            var before = v.Store.RangeCalls;
            Assert.Equal(data, await ReadAllAsync(reader, Chunk));
            var calls = v.Store.RangeCalls - before;
            // 20 chunks with 3-chunk read-ahead: far fewer than 20 requests.
            Assert.True(calls <= 6, $"expected batched reads, got {calls}");
            // Read-ahead never asks for more than 4 chunks at once.
            Assert.All(v.Store.Ranges.Skip(1), r => Assert.True(r.Length <= 4L * VaultChunkMath.CiphertextChunkSize));
        }
    }

    [Fact]
    public async Task Reader_lru_cache_evicts_least_recently_used_chunk()
    {
        using var v = new TempVault();
        var data = RandomBytes(6 * Chunk);
        await v.PutAsync("/f.bin", data);
        // Cache holds 2 chunks; no read-ahead so each random read loads exactly one chunk.
        var reader = (VaultFileReader)await v.Session.OpenReaderAsync("/f.bin", cacheBytes: 2 * Chunk, readAheadChunks: 0);
        using (reader)
        {
            Assert.Equal(2, reader.CacheCapacityChunks);
            await ReadAtAsync(reader, 0, 10);            // chunk 0
            await ReadAtAsync(reader, 3 * Chunk, 10);    // chunk 3
            Assert.Equal(2, reader.CachedChunks);
            await ReadAtAsync(reader, 10, 10);           // touch chunk 0 -> MRU
            await ReadAtAsync(reader, 4 * Chunk, 10);    // chunk 4 evicts chunk 3 (LRU)
            Assert.Equal(2, reader.CachedChunks);

            var before = v.Store.RangeCalls;
            await ReadAtAsync(reader, 20, 10);           // chunk 0 still cached
            Assert.Equal(0, v.Store.RangeCalls - before);
            await ReadAtAsync(reader, 3 * Chunk + 5, 10); // chunk 3 was evicted
            Assert.Equal(1, v.Store.RangeCalls - before);
            Assert.Equal(2, reader.CachedChunks);
        }
    }

    [Fact]
    public async Task Reader_rejects_tampered_chunk_tag()
    {
        using var v = new TempVault();
        var data = RandomBytes(3 * Chunk);
        await v.PutAsync("/g.bin", data);
        // Flip a bit in the tag of chunk 1 (last byte of that ciphertext chunk).
        var tagPos = VaultChunkMath.CiphertextOffsetOfChunk(2) - 1;
        v.Store.Tamper = (key, offset, bytes) =>
        {
            var i = tagPos - offset;
            if (key.EndsWith(".c9r", StringComparison.Ordinal) && i >= 0 && i < bytes.Length && offset >= Cryptor.FileHeaderSize)
                bytes[(int)i] ^= 0x01;
            return bytes;
        };
        using var reader = await v.Session.OpenReaderAsync("/g.bin");
        Assert.Equal(data[..Chunk], await ReadAtAsync(reader, 0, Chunk));
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(async () => await ReadAtAsync(reader, Chunk, 10));
    }

    [Fact]
    public async Task Reader_rejects_tampered_header()
    {
        using var v = new TempVault();
        await v.PutAsync("/h.bin", RandomBytes(100));
        v.Store.Tamper = (key, offset, bytes) =>
        {
            if (offset == 0 && bytes.Length >= Cryptor.FileHeaderSize) bytes[Cryptor.FileHeaderSize - 1] ^= 0x80;
            return bytes;
        };
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => v.Session.OpenReaderAsync("/h.bin"));
    }

    [Fact]
    public async Task Reader_rejects_swapped_chunks_via_chunk_number_aad()
    {
        using var v = new TempVault();
        var data = RandomBytes(3 * Chunk);
        await v.PutAsync("/i.bin", data);
        var node = await v.Session.StatAsync("/i.bin");
        var path = Path.Combine(v.Dir, node.CiphertextKey.Replace('/', Path.DirectorySeparatorChar));
        var cipher = await File.ReadAllBytesAsync(path);
        var c0 = VaultChunkMath.CiphertextOffsetOfChunk(0);
        var c1 = VaultChunkMath.CiphertextOffsetOfChunk(1);
        var size = VaultChunkMath.CiphertextChunkSize;
        var tmp = cipher[(int)c0..(int)(c0 + size)];
        Array.Copy(cipher, (int)c1, cipher, (int)c0, size);
        Array.Copy(tmp, 0, cipher, (int)c1, size);
        await File.WriteAllBytesAsync(path, cipher);

        using var reader = await v.Session.OpenReaderAsync("/i.bin");
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(async () => await ReadAtAsync(reader, 0, 10));
    }

    [Fact]
    public async Task Reader_dispose_zeroes_key_material_and_cached_plaintext_and_then_throws()
    {
        using var v = new TempVault();
        var data = RandomBytes(2 * Chunk);
        await v.PutAsync("/j.bin", data);
        var reader = (VaultFileReader)await v.Session.OpenReaderAsync("/j.bin");
        await ReadAtAsync(reader, 0, 100);
        Assert.Contains(reader.FileKeyForTests.ToArray(), b => b != 0);
        var cached = reader.CachedPlaintextsForTests;
        Assert.NotEmpty(cached);

        reader.Dispose();
        Assert.All(reader.FileKeyForTests.ToArray(), b => Assert.Equal(0, b));
        Assert.All(reader.HeaderNonceForTests.ToArray(), b => Assert.Equal(0, b));
        Assert.All(cached, chunk => Assert.All(chunk, b => Assert.Equal(0, b)));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await reader.ReadAsync(0, new byte[4]));
        reader.Dispose(); // idempotent
    }

    [Fact]
    public void Chunk_math_is_correct_for_small_offsets()
    {
        Assert.Equal(32796, VaultChunkMath.CiphertextChunkSize);
        Assert.Equal(68, VaultChunkMath.HeaderSize);
        Assert.Equal(0, VaultChunkMath.ChunkIndexOf(0));
        Assert.Equal(0, VaultChunkMath.ChunkIndexOf(Chunk - 1));
        Assert.Equal(1, VaultChunkMath.ChunkIndexOf(Chunk));
        Assert.Equal(68, VaultChunkMath.CiphertextOffsetOfChunk(0));
        Assert.Equal(68 + 32796, VaultChunkMath.CiphertextOffsetOfChunk(1));
        Assert.Equal(0, VaultChunkMath.ChunkCount(0));
        Assert.Equal(1, VaultChunkMath.ChunkCount(1));
        Assert.Equal(1, VaultChunkMath.ChunkCount(Chunk));
        Assert.Equal(2, VaultChunkMath.ChunkCount(Chunk + 1));
    }

    [Theory]
    [InlineData(3L * 1024 * 1024 * 1024)]          // 3 GiB (> 2 GiB)
    [InlineData(5L * 1024 * 1024 * 1024 + 12345)]  // > 4 GiB
    [InlineData(12L * 1024 * 1024 * 1024)]         // 12 GiB video
    public void Chunk_math_is_64_bit_beyond_2_and_4_GiB(long clearLength)
    {
        var chunks = VaultChunkMath.ChunkCount(clearLength);
        var full = clearLength / Chunk;
        var rem = clearLength % Chunk;
        var cipherLen = 68 + full * 32796 + (rem == 0 ? 0 : rem + 28);
        Assert.True(cipherLen > int.MaxValue);
        Assert.Equal(clearLength, VaultChunkMath.CleartextLengthFromCiphertextLength(cipherLen));
        Assert.Equal(clearLength, Cryptor.EstimateCleartextSize(cipherLen));

        var lastClear = clearLength - 1;
        var idx = VaultChunkMath.ChunkIndexOf(lastClear);
        Assert.Equal(chunks - 1, idx);
        var cipherOff = VaultChunkMath.CiphertextOffsetOfChunk(idx);
        Assert.Equal(68 + idx * 32796L, cipherOff);
        Assert.True(cipherOff > int.MaxValue || clearLength < 3L * 1024 * 1024 * 1024);
        Assert.True(cipherOff + 32796 >= cipherLen - 32796);
    }
}
