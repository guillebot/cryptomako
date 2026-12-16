using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// ui5 failed with "Backup Sync timed out: no progress for 120s on: Fotos/Vivi/Videos/IMG_3103.MOV"
/// after several big files had uploaded. The stall watchdog kept counting while the put was waiting
/// on the server (folder listing before the PUT, and the response after the body was sent). Those
/// waits now use a generous limit, max(5 min, size / 50 MB/s), while a body that stops mid-transfer
/// still fails after the 120 s stall window.
/// </summary>
[Collection("stall-timing")]
public class BackupServerWaitTests
{
    private static void SetWaitFloor(TimeSpan value) =>
        typeof(BackupSyncEngine).Assembly.GetType("CryptoMako.Vault.StallWatch", throwOnError: true)!
            .GetProperty("ServerWaitMinimum", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(null, value);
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
        public readonly string Root = Path.Combine(Path.GetTempPath(), "cm-wait-" + Guid.NewGuid().ToString("N"));
        public string Vault => Path.Combine(Root, "vault");
        public string Source => Path.Combine(Root, "src");
        public string State => Path.Combine(Root, "state.json");
        public Temp()
        {
            CopyDir(Fixture, Vault);
            Directory.CreateDirectory(Source);
            File.WriteAllBytes(Path.Combine(Source, "clip.mov"), new byte[300_000]);
        }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private enum Mode { SlowResponseAfterBody, SlowListingBeforePut, BodyStopsMidway }

    private sealed class Store : IObjectStore
    {
        private readonly DirectoryObjectStore _inner;
        private readonly Mode _mode;
        private readonly TimeSpan _delay;
        public Store(string root, Mode mode, TimeSpan delay) { _inner = new DirectoryObjectStore(root); _mode = mode; _delay = delay; }

        public Task<byte[]> GetObjectAsync(string key, CancellationToken ct = default) => _inner.GetObjectAsync(key, ct);
        public Task GetObjectAsync(string key, string destinationPath, CancellationToken ct = default) => _inner.GetObjectAsync(key, destinationPath, ct);
        public Task<ListedObject> HeadObjectAsync(string key, CancellationToken ct = default) => _inner.HeadObjectAsync(key, ct);
        public async Task<PrefixListing> ListImmediateAsync(string prefix, CancellationToken ct = default)
        {
            if (_mode == Mode.SlowListingBeforePut && prefix.Contains("/d/", StringComparison.Ordinal))
                await Task.Delay(_delay, ct);
            return await _inner.ListImmediateAsync(prefix, ct);
        }
        public Task PutObjectAsync(string key, byte[] data, CancellationToken ct = default) => _inner.PutObjectAsync(key, data, ct);
        public Task DeleteObjectAsync(string key, CancellationToken ct = default) => _inner.DeleteObjectAsync(key, ct);
        public Task<string?> PutObjectConditionalAsync(string key, byte[] data, PutCondition condition, CancellationToken ct = default)
            => _inner.PutObjectConditionalAsync(key, data, condition, ct);
        public Task PutObjectAsync(string key, string sourceFilePath, CancellationToken ct = default)
            => PutObjectConditionalFromFileAsync(key, sourceFilePath, PutCondition.Unconditional, ct);

        public async Task<string?> PutObjectConditionalFromFileAsync(string key, string sourceFilePath, PutCondition condition, CancellationToken ct = default)
        {
            await using (var src = TransferProgress.Track(File.OpenRead(sourceFilePath), TransferPhase.UploadRead))
            {
                var buf = new byte[64 * 1024];
                long read = 0;
                while (true)
                {
                    if (_mode == Mode.BodyStopsMidway && read >= 128 * 1024)
                        await Task.Delay(Timeout.Infinite, ct);
                    var n = await src.ReadAsync(buf, ct);
                    if (n == 0) break;
                    read += n;
                }
            }
            var etag = await _inner.PutObjectConditionalFromFileAsync(key, sourceFilePath, condition, ct);
            if (_mode == Mode.SlowResponseAfterBody)
                await Task.Delay(_delay, ct); // server finalizing the object before answering
            return etag;
        }
    }

    private async Task<(BackupSyncEngine Engine, VaultSession Session)> Setup(Temp t, Mode mode, TimeSpan delay)
    {
        var session = await VaultSession.UnlockAsync(new Store(t.Vault, mode, delay), "", Password);
        var engine = new BackupSyncEngine { PutStallTimeout = TimeSpan.FromSeconds(2) };
        return (engine, session);
    }

    [Fact]
    public async Task Slow_server_response_after_the_body_does_not_trip_the_stall_timeout()
    {
        SetWaitFloor(TimeSpan.FromSeconds(20));
        try
        {
            using var t = new Temp();
            var (engine, session) = await Setup(t, Mode.SlowResponseAfterBody, TimeSpan.FromSeconds(6));
            await using (session)
            {
                var result = await engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State);
                Assert.Equal(1, result.FilesUploaded);
            }
        }
        finally { SetWaitFloor(TimeSpan.FromMinutes(5)); }
    }

    [Fact]
    public async Task Slow_folder_listing_before_the_put_does_not_trip_the_stall_timeout()
    {
        SetWaitFloor(TimeSpan.FromSeconds(20));
        try
        {
            using var t = new Temp();
            var (engine, session) = await Setup(t, Mode.SlowListingBeforePut, TimeSpan.FromSeconds(6));
            await using (session)
            {
                var result = await engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State);
                Assert.Equal(1, result.FilesUploaded);
            }
        }
        finally { SetWaitFloor(TimeSpan.FromMinutes(5)); }
    }

    [Fact]
    public async Task Server_that_never_answers_still_fails_after_the_response_wait_limit()
    {
        SetWaitFloor(TimeSpan.FromSeconds(4));
        try
        {
            using var t = new Temp();
            var (engine, session) = await Setup(t, Mode.SlowResponseAfterBody, TimeSpan.FromSeconds(60));
            await using (session)
            {
                var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                    engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State));
                Assert.Contains("no response from the server", ex.Message);
            }
        }
        finally { SetWaitFloor(TimeSpan.FromMinutes(5)); }
    }

    [Fact]
    public async Task Body_that_stops_midway_still_fails_after_the_stall_window()
    {
        SetWaitFloor(TimeSpan.FromSeconds(60));
        try
        {
            using var t = new Temp();
            var (engine, session) = await Setup(t, Mode.BodyStopsMidway, TimeSpan.Zero);
            await using (session)
            {
                var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                    engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State));
                Assert.Contains("no progress for 2s", ex.Message);
            }
        }
        finally { SetWaitFloor(TimeSpan.FromMinutes(5)); }
    }
}
