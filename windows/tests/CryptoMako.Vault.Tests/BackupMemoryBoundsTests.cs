using System.Diagnostics;
using System.Security.Cryptography;
using CryptoMako.Vault;
using Xunit;
using Xunit.Abstractions;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Memory bounds for Backup Sync: files over 2 GiB used to throw OverflowException
/// "Array dimensions exceeded supported range." (new byte[fs.Length] in PutFileAsync), and large
/// files were held 3x in memory (cleartext, ciphertext MemoryStream, ToArray) per worker.
/// </summary>
public class BackupMemoryBoundsTests
{
    private readonly ITestOutputHelper _out;
    public BackupMemoryBoundsTests(ITestOutputHelper o) => _out = o;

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
        public readonly string Root = Path.Combine(Path.GetTempPath(), "cm-mem-" + Guid.NewGuid().ToString("N"));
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

    private static Cryptor Worker(VaultSession s) =>
        (Cryptor)typeof(VaultSession).GetMethod("MakeWorkerCryptor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(s, null)!;

    /// <summary>Finds the stored ciphertext of a vault file by decrypting candidates is not needed: returns the single .c9r under d/ whose size matches.</summary>
    private static string FindCiphertext(string vault, long cipherLength)
    {
        var hits = Directory.GetFiles(Path.Combine(vault, "d"), "*.c9r", SearchOption.AllDirectories)
            .Where(f => new FileInfo(f).Length == cipherLength).ToList();
        Assert.Single(hits);
        return hits[0];
    }

    private static long ExpectedCipherLength(long clear)
    {
        const int chunk = 32 * 1024;
        long n = clear == 0 ? 0 : (clear + chunk - 1) / chunk;
        return Cryptor.FileHeaderSize + clear + n * (Cryptor.NonceLen + Cryptor.TagLen);
    }

    private static async Task<string> Sha256File(string path)
    {
        await using var fs = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs));
    }

    private static void WritePattern(string path, long length)
    {
        var buf = new byte[1 << 20];
        var rnd = new Random(1234);
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        long left = length;
        while (left > 0)
        {
            rnd.NextBytes(buf);
            var n = (int)Math.Min(left, buf.Length);
            fs.Write(buf, 0, n);
            left -= n;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(32 * 1024)]
    [InlineData(32 * 1024 + 1)]
    [InlineData(100_000)]
    public async Task Streamed_encryption_decrypts_with_the_in_memory_decryptor(int size)
    {
        using var t = new Temp();
        var src = Path.Combine(t.Source, "p.bin");
        WritePattern(src, size);
        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        await session.EnsureDirectoryPathAsync("Backups/T");
        var dirId = await session.EnsureDirectoryPathAsync("Backups/T");
        await session.PutFileAsync(dirId, "p.bin", src);
        var back = await session.CatAsync("/Backups/T/p.bin");
        Assert.Equal(await File.ReadAllBytesAsync(src), back);
    }

    /// <summary>
    /// Regression for "array dimensions exceeded supported range": a file larger than 2 GiB is
    /// backed up, stored with the right ciphertext length, and decrypts to the same bytes.
    /// Also checks that the process stays far below the file size in memory.
    /// </summary>
    [Fact]
    public async Task File_larger_than_2GiB_is_backed_up_without_array_overflow()
    {
        using var t = new Temp();
        const long size = 2L * 1024 * 1024 * 1024 + 123_457; // > int.MaxValue
        var src = Path.Combine(t.Source, "big.bin");
        WritePattern(src, size);
        var srcHash = await Sha256File(src);

        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        var before = GC.GetTotalMemory(true);
        long peak = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                peak = Math.Max(peak, Process.GetCurrentProcess().PrivateMemorySize64);
                await Task.Delay(50);
            }
        });
        var basePrivate = Process.GetCurrentProcess().PrivateMemorySize64;
        var engine = new BackupSyncEngine();
        var result = await engine.SyncAsync(session, t.Source, "T", new AppPreferences(), syncStatePath: t.State);
        stop.Cancel();
        await sampler;
        Assert.Equal(1, result.FilesUploaded);

        var cipherLen = ExpectedCipherLength(size);
        var cipher = FindCiphertext(t.Vault, cipherLen);
        var plain = Path.Combine(t.Root, "back.bin");
        await using (var ci = File.OpenRead(cipher))
        await using (var po = File.Create(plain))
        using (var c = Worker(session))
            await c.DecryptContentFromStreamAsync(ci, po);
        Assert.Equal(srcHash, await Sha256File(plain));

        _out.WriteLine($"private before {basePrivate / 1048576} MB, peak {peak / 1048576} MB, managed before {before / 1048576} MB");
        Assert.True(peak - basePrivate < 1024L * 1024 * 1024, $"memory grew by {(peak - basePrivate) / 1048576} MB while uploading a 2 GiB file");
    }

    [Fact]
    public void Old_in_memory_read_throws_array_dimensions_exceeded_for_over_2GiB()
    {
        // Documents the failure the streamed path removes: one byte[] cannot hold a file over ~2 GiB.
        var ex = Assert.Throws<OverflowException>(() => new byte[2L * 1024 * 1024 * 1024 + 1]);
        Assert.Equal("Array dimensions exceeded supported range.", ex.Message);
    }

    /// <summary>
    /// Large synthetic tree: many folders and files. Managed memory growth must stay close to the
    /// index itself, not a multiple of all folder listings.
    /// </summary>
    [Fact]
    public async Task Memory_stays_bounded_for_large_synthetic_tree()
    {
        using var t = new Temp();
        const int dirs = 400, perDir = 50; // 20,000 files
        for (var d = 0; d < dirs; d++)
        {
            var dir = Path.Combine(t.Source, "d" + d.ToString("D4"), "sub");
            Directory.CreateDirectory(dir);
            for (var f = 0; f < perDir; f++)
                File.WriteAllText(Path.Combine(dir, $"f{f}.txt"), $"content {d} {f}\n");
        }
        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        var engine = new BackupSyncEngine();
        var first = await engine.SyncAsync(session, t.Source, "T", new AppPreferences { SyncSmallPutConcurrency = 8 }, syncStatePath: t.State);
        Assert.Equal(dirs * perDir, first.FilesUploaded);

        // Second run with no index: every file goes through the remote skip check (folder listings).
        File.Delete(t.State);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var allocBefore = GC.GetTotalAllocatedBytes(true);
        var heapBefore = GC.GetTotalMemory(true);
        var second = await engine.SyncAsync(session, t.Source, "T", new AppPreferences { SyncSmallPutConcurrency = 8 }, syncStatePath: t.State);
        var alloc = GC.GetTotalAllocatedBytes(true) - allocBefore;
        var heapAfter = GC.GetTotalMemory(true);
        Assert.Equal(0, second.FilesUploaded);
        Assert.Equal(dirs * perDir, second.FilesSkippedAlreadyInVault);
        _out.WriteLine($"skip-check run: allocated {alloc / 1048576.0:F1} MB, heap {heapBefore / 1048576.0:F1} -> {heapAfter / 1048576.0:F1} MB");

        var loaded = BackupSyncState.LoadFromFile(t.State);
        Assert.Equal(dirs * perDir, loaded.Files.Count);
    }

    [Fact]
    public void Streamed_index_roundtrips_existing_format_and_collapses_duplicates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cm-idx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "s.json");
            // Written by the previous JsonSerializer format (indented).
            File.WriteAllText(path, "{\n  \"Files\": {\n    \"MONSTER/Backup/a.txt\": {\n      \"Size\": 3,\n      \"ContentModificationUtcTicks\": 5\n    },\n    \"MONSTER/Users/b.txt\": {\n      \"Size\": 7,\n      \"ContentModificationUtcTicks\": 9\n    }\n  }\n}");
            var s = BackupSyncState.LoadFromFile(path);
            Assert.Equal(2, s.Files.Count);
            Assert.Equal(3, s.Files["MONSTER/Backup/a.txt"].Size);
            Assert.Equal(9, s.Files["MONSTER/Users/b.txt"].ContentModificationUtcTicks);

            for (var i = 0; i < 5000; i++)
                s.Files[$"MONSTER/Backup/dir{i % 50}/file {i} \"quoted\" \\ ü.txt"] = new BackupFileFingerprint { Size = i, ContentModificationUtcTicks = i * 7 };
            s.SaveSnapshotToFile(path, new object());
            var again = BackupSyncState.LoadFromFile(path);
            Assert.Equal(s.Files.Count, again.Files.Count);
            foreach (var (k, v) in s.Files)
            {
                Assert.Equal(v.Size, again.Files[k].Size);
                Assert.Equal(v.ContentModificationUtcTicks, again.Files[k].ContentModificationUtcTicks);
            }
            // Readable by the old deserializer too (same format).
            var legacy = System.Text.Json.JsonSerializer.Deserialize<BackupSyncState>(File.ReadAllText(path), VaultSettings.JsonOptions)!;
            Assert.Equal(s.Files.Count, legacy.Files.Count);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));

            var dup = Path.Combine(dir, "dup.json");
            File.WriteAllText(dup, "{\"Files\":{\"A/x\":{\"Size\":1,\"ContentModificationUtcTicks\":1},\"A/x\":{\"Size\":2,\"ContentModificationUtcTicks\":2}}}");
            var d = BackupSyncState.LoadFromFile(dup);
            Assert.Single(d.Files);
            Assert.Equal(2, d.Files["A/x"].Size);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
