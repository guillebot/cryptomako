using System.Diagnostics;
using System.Net;
using CryptoMako.S3;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Backup puts used to have a fixed 120 s wall-clock cap (and HttpClient.Timeout of 100 s covered
/// sending the body), so multi-GB videos failed with "Backup Sync timed out after 120s".
/// A put now fails only when it stops moving bytes for the stall window.
/// </summary>
public class BackupUploadTimeoutTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "fixtures", "vault"));
    private static string Password => File.ReadAllText(Path.Combine(Fixture, "..", "PASSWORD")).TrimEnd('\n', '\r');

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(d.Replace(from, to));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, f.Replace(from, to), overwrite: true);
    }

    private sealed class Temp : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "cm-timeout-" + Guid.NewGuid().ToString("N"));
        public string Vault => Path.Combine(Root, "vault");
        public string Source => Path.Combine(Root, "src");
        public string State => Path.Combine(Root, "state.json");
        public Temp()
        {
            CopyDir(Fixture, Vault);
            Directory.CreateDirectory(Source);
        }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private static void WritePattern(string path, int length)
    {
        var buf = new byte[length];
        new Random(42).NextBytes(buf);
        File.WriteAllBytes(path, buf);
    }

    private enum Mode { SlowButProgressing, StalledDuringUpload }

    /// <summary>Directory store whose streamed file puts are slow (progressing) or stop completely.</summary>
    private sealed class SlowStore : IObjectStore
    {
        private readonly DirectoryObjectStore _inner;
        private readonly Mode _mode;
        public SlowStore(string root, Mode mode) { _inner = new DirectoryObjectStore(root); _mode = mode; }

        public Task<byte[]> GetObjectAsync(string key, CancellationToken ct = default) => _inner.GetObjectAsync(key, ct);
        public Task GetObjectAsync(string key, string destinationPath, CancellationToken ct = default) => _inner.GetObjectAsync(key, destinationPath, ct);
        public Task<ListedObject> HeadObjectAsync(string key, CancellationToken ct = default) => _inner.HeadObjectAsync(key, ct);
        public Task<PrefixListing> ListImmediateAsync(string prefix, CancellationToken ct = default) => _inner.ListImmediateAsync(prefix, ct);
        public Task PutObjectAsync(string key, byte[] data, CancellationToken ct = default) => _inner.PutObjectAsync(key, data, ct);
        public Task DeleteObjectAsync(string key, CancellationToken ct = default) => _inner.DeleteObjectAsync(key, ct);
        public Task<string?> PutObjectConditionalAsync(string key, byte[] data, PutCondition condition, CancellationToken ct = default)
            => _inner.PutObjectConditionalAsync(key, data, condition, ct);

        public Task PutObjectAsync(string key, string sourceFilePath, CancellationToken ct = default)
            => PutObjectConditionalFromFileAsync(key, sourceFilePath, PutCondition.Unconditional, ct);

        public async Task<string?> PutObjectConditionalFromFileAsync(string key, string sourceFilePath, PutCondition condition, CancellationToken ct = default)
        {
            // Read the ciphertext slowly, reporting progress like the real stores do, or stop dead.
            await using var src = TransferProgress.Track(File.OpenRead(sourceFilePath));
            var buf = new byte[64 * 1024];
            var chunks = 0;
            while (true)
            {
                if (_mode == Mode.StalledDuringUpload && chunks == 2)
                    await Task.Delay(Timeout.Infinite, ct); // never moves another byte
                await Task.Delay(150, ct);
                var n = await src.ReadAsync(buf, ct);
                if (n == 0) break;
                chunks++;
            }
            return await _inner.PutObjectConditionalFromFileAsync(key, sourceFilePath, condition, ct);
        }
    }

    [Fact]
    public async Task Slow_but_progressing_upload_past_the_stall_window_succeeds()
    {
        using var t = new Temp();
        WritePattern(Path.Combine(t.Source, "video.mp4"), 3 * 1024 * 1024); // ~96 chunks x 150 ms = ~14 s
        var session = await VaultSession.UnlockAsync(new SlowStore(t.Vault, Mode.SlowButProgressing), "", Password);
        await using (session)
        {
            var engine = new BackupSyncEngine { PutStallTimeout = TimeSpan.FromSeconds(3) };
            var sw = Stopwatch.StartNew();
            var result = await engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State);
            sw.Stop();
            Assert.Equal(1, result.FilesUploaded);
            Assert.Equal(0, result.FilesFailed);
            // The upload ran well past the stall window (the old fixed cap behaved like this window).
            Assert.True(sw.Elapsed > TimeSpan.FromSeconds(6), $"elapsed {sw.Elapsed}");
            var back = await session.CatAsync("/Backups/T/video.mp4");
            Assert.Equal(File.ReadAllBytes(Path.Combine(t.Source, "video.mp4")), back);
        }
    }

    [Fact]
    public async Task Upload_that_stops_moving_bytes_times_out_after_the_stall_window()
    {
        using var t = new Temp();
        WritePattern(Path.Combine(t.Source, "video.mp4"), 3 * 1024 * 1024);
        var session = await VaultSession.UnlockAsync(new SlowStore(t.Vault, Mode.StalledDuringUpload), "", Password);
        await using (session)
        {
            var engine = new BackupSyncEngine { PutStallTimeout = TimeSpan.FromSeconds(2) };
            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State));
            sw.Stop();
            Assert.Contains("no progress for 2s on: video.mp4", ex.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"elapsed {sw.Elapsed}");
        }
    }

    [Fact]
    public async Task Normal_backup_still_uploads_with_default_stall_window()
    {
        using var t = new Temp();
        WritePattern(Path.Combine(t.Source, "a.bin"), 200_000);
        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        var result = await new BackupSyncEngine().SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State);
        Assert.Equal(1, result.FilesUploaded);
    }

    // ---- HTTP layer -----------------------------------------------------------------------

    private sealed class SlowBodyHandler : HttpMessageHandler
    {
        public TimeSpan HeaderDelay { get; init; } = TimeSpan.Zero;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null)
            {
                // Consume the body slowly, like a slow uplink sending a big file.
                await using var body = await request.Content.ReadAsStreamAsync(ct);
                var buf = new byte[16 * 1024];
                while (await body.ReadAsync(buf, ct) > 0)
                    await Task.Delay(100, ct);
            }
            if (HeaderDelay > TimeSpan.Zero)
                await Task.Delay(HeaderDelay, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        }
    }

    private static DelegatingHandler NewTimeoutHandler(HttpMessageHandler inner, TimeSpan timeout)
    {
        var type = typeof(ProxyHttp).Assembly.GetType("CryptoMako.Vault.SmallRequestTimeoutHandler", throwOnError: true)!;
        return (DelegatingHandler)Activator.CreateInstance(type,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            binder: null, args: new object[] { inner, timeout }, culture: null)!;
    }

    private sealed class SlowReadStream : Stream
    {
        private readonly MemoryStream _inner;
        public SlowReadStream(byte[] data) => _inner = new MemoryStream(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(100, ct);
            return await _inner.ReadAsync(buffer, ct);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Streamed_file_upload_is_not_cut_by_the_small_request_timeout()
    {
        using var client = new HttpClient(NewTimeoutHandler(new SlowBodyHandler(), TimeSpan.FromSeconds(1)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var req = new HttpRequestMessage(HttpMethod.Put, "https://example.invalid/bucket/key")
        {
            Content = new StreamContent(new SlowReadStream(new byte[40 * 16 * 1024])), // ~4 s of slow sending
        };
        ProxyHttp.MarkStreamingUpload(req);
        var sw = Stopwatch.StartNew();
        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(sw.Elapsed > TimeSpan.FromSeconds(2), $"elapsed {sw.Elapsed}");
    }

    [Fact]
    public async Task Unmarked_slow_request_still_hits_the_small_request_timeout()
    {
        using var client = new HttpClient(NewTimeoutHandler(new SlowBodyHandler(), TimeSpan.FromSeconds(1)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var req = new HttpRequestMessage(HttpMethod.Put, "https://example.invalid/bucket/key")
        {
            Content = new StreamContent(new SlowReadStream(new byte[40 * 16 * 1024])),
        };
        await Assert.ThrowsAsync<TaskCanceledException>(() => client.SendAsync(req));
    }

    [Fact]
    public async Task Small_request_whose_response_is_late_still_times_out()
    {
        using var client = new HttpClient(NewTimeoutHandler(new SlowBodyHandler { HeaderDelay = TimeSpan.FromSeconds(10) }, TimeSpan.FromSeconds(1)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var req = new HttpRequestMessage(HttpMethod.Head, "https://example.invalid/bucket/key");
        await Assert.ThrowsAsync<TaskCanceledException>(() => client.SendAsync(req));
    }

    [Fact]
    public void S3_http_client_has_no_whole_request_timeout()
    {
        using var client = S3ObjectStore.CreateHttpClient(new AppPreferences { ProxyMode = "direct" });
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(100), ProxyHttp.SmallRequestTimeout);
    }
}
