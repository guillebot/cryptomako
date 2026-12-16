using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using CryptoMako.App;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// ui5 showed "Speed: 8.76 Gbps" (about 1.1 GB/s) on a 1 GbE link. Causes: the speed was
/// recomputed when a file finished (whole file size divided by the short time since the previous
/// completion), and the live speed used displayed bytes, which include local encryption.
/// Speed now counts only ciphertext bytes handed to the store for upload, over an 8 s sliding window.
/// </summary>
public class BackupSpeedTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "fixtures", "vault"));
    private static string Password => File.ReadAllText(Path.Combine(Fixture, "..", "PASSWORD")).TrimEnd('\n', '\r');
    private static Assembly VaultAsm => typeof(BackupSyncEngine).Assembly;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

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
        public readonly string Root = Path.Combine(Path.GetTempPath(), "cm-speed-" + Guid.NewGuid().ToString("N"));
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

    private static void WriteRandom(string path, int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
    }

    /// <summary>Reads the upload body at about <see cref="BytesPerSecond"/>, optionally with a pause before reading.</summary>
    private sealed class PacedStore : IObjectStore
    {
        private readonly DirectoryObjectStore _inner;
        public int BytesPerSecond { get; init; } = 4 * 1024 * 1024;
        public int DelayBeforeReadMs { get; init; }
        public PacedStore(string root) => _inner = new DirectoryObjectStore(root);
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
            if (DelayBeforeReadMs > 0) await Task.Delay(DelayBeforeReadMs, ct);
            await using var src = TransferProgress.Track(File.OpenRead(sourceFilePath), TransferPhase.UploadRead);
            var chunk = 256 * 1024;
            var buf = new byte[chunk];
            while (true)
            {
                await Task.Delay(Math.Max(1, chunk * 1000 / BytesPerSecond), ct);
                if (await src.ReadAsync(buf, ct) == 0) break;
            }
            return await _inner.PutObjectConditionalFromFileAsync(key, sourceFilePath, condition, ct);
        }
    }

    private sealed class Collector : IProgress<BackupSyncProgressUpdate>
    {
        public readonly ConcurrentQueue<BackupSyncProgressUpdate> Items = new();
        public void Report(BackupSyncProgressUpdate value) => Items.Enqueue(value);
    }

    // ---- sliding window meter -----------------------------------------------------------

    private static object NewMeter(TimeSpan window)
    {
        var t = VaultAsm.GetType("CryptoMako.Vault.SlidingByteRateMeter", throwOnError: true)!;
        return Activator.CreateInstance(t, Any, null, new object[] { window }, null)!;
    }

    private static double Sample(object meter, long nowMs, long bytes) =>
        (double)meter.GetType().GetMethod("Sample", Any)!.Invoke(meter, new object[] { nowMs, bytes })!;

    [Fact]
    public void Meter_reports_steady_network_rate_over_window()
    {
        var m = NewMeter(TimeSpan.FromSeconds(8));
        double rate = 0;
        const long perTick = 5_000_000; // 10 MB/s sampled every 500 ms
        for (var i = 0; i <= 40; i++)
            rate = Sample(m, 1000 + i * 500, i * perTick);
        Assert.InRange(rate, 9_000_000, 11_000_000);
    }

    [Fact]
    public void Meter_does_not_turn_a_completion_burst_into_gigabytes_per_second()
    {
        var m = NewMeter(TimeSpan.FromSeconds(8));
        double rate = 0;
        long bytes = 0;
        long now = 1000;
        for (var i = 0; i < 16; i++) { rate = Sample(m, now, bytes); now += 500; bytes += 5_000_000; } // ~10 MB/s
        // A 4 GB file "completes" 0.5 s after the previous sample: ui5 computed 4 GB / 0.5 s = 8 GB/s.
        bytes += 4_000_000_000L;
        rate = Sample(m, now, bytes);
        Assert.True(rate < 1_000_000_000, $"burst inflated rate to {rate} B/s");
    }

    [Fact]
    public void Meter_ignores_samples_when_counter_does_not_move()
    {
        var m = NewMeter(TimeSpan.FromSeconds(8));
        double rate = 0;
        for (var i = 0; i <= 10; i++) rate = Sample(m, 1000 + i * 500, 0); // skipped files: nothing sent
        Assert.Equal(0, rate);
    }

    // ---- engine -------------------------------------------------------------------------

    [Fact]
    public async Task Encrypt_bytes_do_not_count_as_network_speed_and_phase_says_encrypting()
    {
        using var t = new Temp();
        const int size = 32 * 1024 * 1024;
        WriteRandom(Path.Combine(t.Source, "big.bin"), size, 3);

        // The store waits 3 s before reading the body: the file is encrypted, nothing is on the network.
        var session = await VaultSession.UnlockAsync(new PacedStore(t.Vault) { DelayBeforeReadMs = 3000, BytesPerSecond = 8 * 1024 * 1024 }, "", Password);
        await using (session)
        {
            var c = new Collector();
            var result = await new BackupSyncEngine().SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State, syncProgress: c);
            Assert.Equal(1, result.FilesUploaded);
            var all = c.Items.ToList();
            var waiting = all.Where(u => u.Phase == "uploading" && u.FilesDone == 0 && u.Encrypting).ToList();
            Assert.True(waiting.Count >= 2, $"encrypting reports: {waiting.Count}");
            Assert.All(waiting, u => Assert.Equal(0, u.BytesPerSecond));
            // Once uploading, the speed is bounded by the paced ~8 MiB/s store, never disk/encrypt speed.
            var uploading = all.Where(u => u.Phase == "uploading" && u.FilesDone == 0 && !u.Encrypting && u.BytesPerSecond > 0).ToList();
            Assert.NotEmpty(uploading);
            Assert.All(uploading, u => Assert.True(u.BytesPerSecond < 40 * 1024 * 1024, $"speed {u.BytesPerSecond} B/s"));
        }
    }

    [Fact]
    public async Task Skipped_files_do_not_inflate_speed()
    {
        using var t = new Temp();
        const long big = 2L * 1024 * 1024 * 1024; // sparse: skipped on the second run, never uploaded
        using (var fs = File.Create(Path.Combine(t.Source, "already.bin"))) fs.SetLength(big);
        var newPath = Path.Combine(t.Source, "new.bin");
        WriteRandom(newPath, 24 * 1024 * 1024, 5);

        // First run on a paced store uploads both; then forget only new.bin so the second run skips the 2 GiB file.
        {
            var s1 = await VaultSession.UnlockAsync(new DirectoryObjectStore(t.Vault), "", Password);
            await using (s1)
            {
                var r1 = await new BackupSyncEngine().SyncAsync(s1, t.Source, "T", new AppPreferences(), syncStatePath: t.State);
                Assert.Equal(2, r1.FilesUploaded);
            }
        }
        var state = File.ReadAllText(t.State);
        Assert.Contains("new.bin", state);
        File.Delete(t.State); // re-evaluate everything against the vault (skip-if-exists by size)

        var session = await VaultSession.UnlockAsync(new PacedStore(t.Vault) { BytesPerSecond = 6 * 1024 * 1024 }, "", Password);
        await using (session)
        {
            WriteRandom(newPath, 24 * 1024 * 1024 + 4096, 6); // different size, so it is uploaded rather than skipped
            var c = new Collector();
            var r2 = await new BackupSyncEngine().SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State, syncProgress: c);
            Assert.True(r2.FilesSkipped >= 1, $"skipped {r2.FilesSkipped}");
            var speeds = c.Items.Where(u => u.Phase == "uploading").Select(u => u.BytesPerSecond).ToList();
            Assert.NotEmpty(speeds);
            // 2 GiB skipped in well under a second would read as many GB/s if counted.
            Assert.All(speeds, s => Assert.True(s < 30 * 1024 * 1024, $"speed {s} B/s inflated by skipped bytes"));
        }
    }

    // ---- units --------------------------------------------------------------------------

    [Fact]
    public void FormatRate_converts_bytes_to_decimal_bits_once()
    {
        Assert.Equal("8.0 Mbps", MainViewModel.FormatRate(1_000_000));      // 1 MB/s = 8 Mbps
        Assert.Equal("800.0 Mbps", MainViewModel.FormatRate(100_000_000));  // 100 MB/s ~ 1 GbE line rate
        Assert.Equal("1.00 Gbps", MainViewModel.FormatRate(125_000_000));
        Assert.Equal("500 bps", MainViewModel.FormatRate(62.5));
        Assert.Equal("8.0 kbps", MainViewModel.FormatRate(1000));
        Assert.Equal("", MainViewModel.FormatRate(0));
    }
}
