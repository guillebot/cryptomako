from pathlib import Path
path = Path(r"windows/tests/CryptoMako.Vault.Tests/BackupSyncTests.cs")
text = path.read_text(encoding="utf-8")
needle = "    private sealed class SyncProgressCollector"
test = r'''
    [Fact]
    public async Task CollectJobs_prunes_excluded_directory_trees_fast()
    {
        // Regression: EnumerateFiles(AllDirectories) walked AppData/node_modules fully
        // while filtering after the fact — Counting went silent for minutes on home Sync.
        var vaultDir = Path.Combine(Path.GetTempPath(), "cm-vault-prune-" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(Path.GetTempPath(), "cm-src-prune-" + Guid.NewGuid().ToString("N"));
        var keepDir = Path.Combine(sourceDir, "keep");
        var stormDir = Path.Combine(sourceDir, "node_modules");
        var appData = Path.Combine(sourceDir, "AppData");
        Directory.CreateDirectory(keepDir);
        Directory.CreateDirectory(stormDir);
        Directory.CreateDirectory(appData);
        for (var i = 0; i < 40; i++)
            await File.WriteAllTextAsync(Path.Combine(keepDir, $"k{i:D3}.txt"), "keep" + i);
        // Storm large enough that a non-pruning walk would dominate wall time.
        for (var i = 0; i < 4000; i++)
            await File.WriteAllTextAsync(Path.Combine(stormDir, $"n{i:D4}.dat"), "x");
        for (var i = 0; i < 2000; i++)
            await File.WriteAllTextAsync(Path.Combine(appData, $"a{i:D4}.dat"), "y");

        try
        {
            var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "fixtures", "vault"));
            Assert.True(Directory.Exists(fixture));
            var pass = File.ReadAllText(Path.GetFullPath(Path.Combine(fixture, "..", "PASSWORD"))).TrimEnd('\n', '\r');
            CopyDir(fixture, vaultDir);
            await using var session = VaultSession.UnlockLocal(vaultDir, pass);

            var scanning = new List<BackupSyncProgressUpdate>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var engine = new BackupSyncEngine();
            var result = await engine.SyncAsync(
                session,
                sourceDir,
                "PruneTest",
                new AppPreferences { SyncSmallPutConcurrency = 4, SyncMediumPutConcurrency = 1, SyncLargePutConcurrency = 1 },
                syncProgress: new SyncProgressCollector(scanning));
            sw.Stop();

            Assert.Equal(40, result.FilesScanned);
            Assert.True(scanning.Count >= 2, $"expected live scanning updates, got {scanning.Count}");
            Assert.DoesNotContain(scanning, u => (u.CurrentPath ?? "").Contains("node_modules", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(scanning, u => (u.CurrentPath ?? "").Contains("AppData", StringComparison.OrdinalIgnoreCase));
            Assert.True(sw.ElapsedMilliseconds < 15000, $"prune walk too slow: {sw.ElapsedMilliseconds}ms (likely still descending into storms)");
        }
        finally
        {
            try { Directory.Delete(sourceDir, true); } catch { /* ignore */ }
            try { Directory.Delete(vaultDir, true); } catch { /* ignore */ }
        }
    }

'''
if needle not in text:
    raise SystemExit("needle missing")
if "CollectJobs_prunes_excluded_directory_trees_fast" in text:
    print("test already present")
else:
    path.write_text(text.replace(needle, test + needle, 1), encoding="utf-8", newline="\n")
    print("test inserted")
