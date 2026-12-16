using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// During one very long file, ui5 showed no movement in %, speed or ETA, because progress was
/// only reported when a file finished. Byte-level progress now moves within a file, in both the
/// encrypt-to-temp phase and the streaming upload, at most about twice a second.
/// </summary>
public class BackupLiveProgressTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "fixtures", "vault"));
    private static string Password => File.ReadAllText(Path.Combine(Fixture, "..", "PASSWORD")).TrimEnd('\n', '\r');
    private static Assembly VaultAsm => typeof(BackupSyncEngine).Assembly;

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
        public readonly string Root = Path.Combine(Path.GetTempPath(), "cm-live-" + Guid.NewGuid().ToString("N"));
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

    // ---- throttle -----------------------------------------------------------------------

    private static object NewThrottle(TimeSpan interval)
    {
        var t = VaultAsm.GetType("CryptoMako.Vault.ProgressThrottle", throwOnError: true)!;
        return Activator.CreateInstance(t, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { interval }, null)!;
    }

    private static bool ShouldEmit(object throttle, long nowMs) =>
        (bool)throttle.GetType().GetMethod("ShouldEmit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(throttle, new object[] { nowMs })!;

    [Fact]
    public void Throttle_allows_about_two_updates_per_second()
    {
        var t = NewThrottle(TimeSpan.FromMilliseconds(500));
        var emitted = new List<long>();
        for (long now = 10_000; now < 13_000; now += 10) // a call every 10 ms for 3 s
            if (ShouldEmit(t, now)) emitted.Add(now);
        Assert.Equal(6, emitted.Count);
        for (var i = 1; i < emitted.Count; i++)
            Assert.True(emitted[i] - emitted[i - 1] >= 500);
    }

    [Fact]
    public void Throttle_is_safe_under_concurrent_callers()
    {
        var t = NewThrottle(TimeSpan.FromMilliseconds(500));
        var count = 0;
        Parallel.For(0, 64, _ => { if (ShouldEmit(t, 50_000)) Interlocked.Increment(ref count); });
        Assert.Equal(1, count);
    }

    // ---- progress counters --------------------------------------------------------------

    private static object NewFileProgress(long size)
    {
        var t = VaultAsm.GetType("CryptoMako.Vault.FileByteProgress", throwOnError: true)!;
        return Activator.CreateInstance(t, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { size }, null)!;
    }

    private static void Add(object fp, TransferPhase phase, long bytes) =>
        fp.GetType().GetMethod("Add", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(fp, new object[] { phase, bytes });

    private static long Display(object fp) =>
        (long)fp.GetType().GetProperty("DisplayBytes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(fp)!;

    [Fact]
    public void File_progress_moves_in_encrypt_phase_then_upload_phase()
    {
        const long size = 1_000_000;
        var fp = NewFileProgress(size);
        Assert.Equal(0, Display(fp));

        Add(fp, TransferPhase.EncryptRead, size / 2);
        Add(fp, TransferPhase.EncryptWrite, 250_000);
        var quarter = Display(fp);
        Assert.InRange(quarter, size / 4 - 2, size / 4 + 2); // half of the encrypt half

        Add(fp, TransferPhase.EncryptRead, size / 2);
        Add(fp, TransferPhase.EncryptWrite, 250_500);
        var encrypted = Display(fp);
        Assert.InRange(encrypted, size / 2 - 2, size / 2 + 2);

        Add(fp, TransferPhase.UploadRead, 250_250);
        var uploading = Display(fp);
        Assert.True(uploading > encrypted, $"{uploading} > {encrypted}");
        Assert.InRange(uploading, size * 3 / 4 - 2, size * 3 / 4 + 2);

        Add(fp, TransferPhase.UploadRead, 250_250);
        Assert.Equal(size, Display(fp));
    }

    [Fact]
    public async Task Progress_stream_counts_reads_for_its_phase()
    {
        var fp = NewFileProgress(1000);
        var begin = typeof(TransferProgress).GetMethod("Begin", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { VaultAsm.GetType("CryptoMako.Vault.StallWatch")!, VaultAsm.GetType("CryptoMako.Vault.FileByteProgress")! }, null)!;
        using var scope = (IDisposable)begin.Invoke(null, new object?[] { null, fp })!;
        await using var s = TransferProgress.Track(new MemoryStream(new byte[1000]), TransferPhase.EncryptRead);
        var buf = new byte[400];
        Assert.Equal(400, await s.ReadAsync(buf.AsMemory(0, 400)));
        Assert.Equal(100, s.Read(buf, 0, 100));
        Assert.InRange(Display(fp), 249, 251); // 500 of 1000 encrypted -> a quarter of the file
    }

    // ---- engine -------------------------------------------------------------------------

    private sealed class SlowUploadStore : IObjectStore
    {
        private readonly DirectoryObjectStore _inner;
        public SlowUploadStore(string root) => _inner = new DirectoryObjectStore(root);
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
            await using var src = TransferProgress.Track(File.OpenRead(sourceFilePath), TransferPhase.UploadRead);
            var buf = new byte[256 * 1024];
            while (true)
            {
                await Task.Delay(120, ct);
                if (await src.ReadAsync(buf, ct) == 0) break;
            }
            return await _inner.PutObjectConditionalFromFileAsync(key, sourceFilePath, condition, ct);
        }
    }

    private sealed class Collector : IProgress<BackupSyncProgressUpdate>
    {
        public readonly ConcurrentQueue<(long Ticks, BackupSyncProgressUpdate U)> Items = new();
        public void Report(BackupSyncProgressUpdate value) => Items.Enqueue((Stopwatch.GetTimestamp(), value));
    }

    [Fact]
    public async Task Bytes_percent_speed_and_eta_inputs_move_within_one_large_file()
    {
        using var t = new Temp();
        const int size = 24 * 1024 * 1024;
        var data = new byte[size];
        new Random(7).NextBytes(data);
        File.WriteAllBytes(Path.Combine(t.Source, "big.mov"), data);

        var session = await VaultSession.UnlockAsync(new SlowUploadStore(t.Vault), "", Password);
        await using (session)
        {
            var collector = new Collector();
            var engine = new BackupSyncEngine();
            var result = await engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State, syncProgress: collector);
            Assert.Equal(1, result.FilesUploaded);

            // Reports while the single file was still in flight (0 files done).
            var mid = collector.Items.Select(i => i.U).Where(u => u.Phase == "uploading" && u.WalkFinished && u.FilesDone == 0 && u.BytesDone > 0).ToList();
            Assert.True(mid.Count >= 3, $"mid-file reports: {mid.Count}");
            for (var i = 1; i < mid.Count; i++)
                Assert.True(mid[i].BytesDone >= mid[i - 1].BytesDone, "bytes never go backwards");
            Assert.True(mid.Select(u => u.BytesDone).Distinct().Count() >= 3, "bytes advance within the file");
            // Encryption of 24 MiB takes well under one 500 ms tick here; the encrypt-phase share is covered by File_progress_moves_in_encrypt_phase_then_upload_phase.
            Assert.Contains(mid, u => u.BytesDone > size / 2 && u.BytesDone < size); // seen during upload
            Assert.Contains(mid, u => u.BytesPerSecond > 0);
            // The body can be fully sent (100%) while the put still waits for the server response, so 100% with 0 files done is valid.
            Assert.All(mid, u => Assert.True(u.BytesDone <= size));
            Assert.Contains(mid, u => u.BytesDone < size);
        }
    }
}
