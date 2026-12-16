using System.Text;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>BackupSyncEngine sync mode uses conflict-safe uploads and keeps conflict copies.</summary>
public sealed class SyncConflictTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var d in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, d)));
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(dst, Path.GetRelativePath(src, f)), true);
    }

    [Theory]
    [InlineData("report (Conflict from PC 2026-12-15 0830).txt", true)]
    [InlineData("archive.tar (Conflict from abc 2026-12-15 0830 2).gz", true)]
    [InlineData("README (Conflict from PC 2026-12-15 0830)", true)]
    [InlineData("report.txt", false)]
    [InlineData("Conflict from PC.txt", false)]
    public void Conflict_copy_name_detection(string name, bool expected)
        => Assert.Equal(expected, VaultSession.IsConflictCopyName(name));

    [Fact]
    public async Task Sync_mode_remote_change_makes_conflict_copy_and_prune_keeps_it()
    {
        var vaultDir = Path.Combine(Path.GetTempPath(), "cm-vault-sc-" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(Path.GetTempPath(), "cm-src-sc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "doc.txt"), "v1\n");
        try
        {
            CopyTree(Path.Combine(RepoRoot, "fixtures", "vault"), vaultDir);
            var pass = File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "PASSWORD")).TrimEnd('\n', '\r');
            var store = new RecordingConditionalStore(vaultDir);
            await using var session = await VaultSession.UnlockAsync(store, "", pass);
            session.ConflictDeviceName = "PC";
            var prefs = new AppPreferences
            {
                BackupTransferMode = AppPreferences.BackupTransferModeSync,
                SyncSmallPutConcurrency = 1,
                SyncMediumPutConcurrency = 1,
                SyncLargePutConcurrency = 1,
            };
            var engine = new BackupSyncEngine();
            var statePath = Path.Combine(Path.GetTempPath(), "cm-state-sc-" + Guid.NewGuid().ToString("N") + ".json");

            await engine.SyncAsync(session, sourceDir, "ConflictSync", prefs, syncStatePath: statePath);
            var leaf = await session.EnsureDirectoryPathAsync("Backups/ConflictSync");
            var doc = (await session.ListNodesByDirIdAsync(leaf)).Single(n => n.CleartextName == "doc.txt");
            Assert.True(store.For(doc.CiphertextKey).Last().IfNoneMatchAny);

            // Another device changes doc.txt; the local copy changes too.
            var path = Path.Combine(vaultDir, doc.CiphertextKey.Replace('/', Path.DirectorySeparatorChar));
            var serverBytes = Encoding.UTF8.GetBytes("server-side change, not ciphertext");
            await File.WriteAllBytesAsync(path, serverBytes);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "doc.txt"), "v2 local\n");
            File.SetLastWriteTimeUtc(Path.Combine(sourceDir, "doc.txt"), DateTime.UtcNow.AddMinutes(2));

            await engine.SyncAsync(session, sourceDir, "ConflictSync", prefs, syncStatePath: statePath);

            Assert.Equal(serverBytes, await File.ReadAllBytesAsync(path));
            var names = (await session.ListNodesByDirIdAsync(leaf)).Select(n => n.CleartextName).ToList();
            var conflict = Assert.Single(names, n => n.StartsWith("doc (Conflict from PC ", StringComparison.Ordinal));
            Assert.Equal("v2 local\n", Encoding.UTF8.GetString(await session.CatAsync("/Backups/ConflictSync/" + conflict)));

            // A later sync (prune) must not delete the conflict copy.
            await engine.SyncAsync(session, sourceDir, "ConflictSync", prefs, syncStatePath: statePath);
            names = (await session.ListNodesByDirIdAsync(leaf)).Select(n => n.CleartextName).ToList();
            Assert.Contains(conflict, names);
            Assert.Equal(serverBytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            try { Directory.Delete(sourceDir, true); } catch { }
            try { Directory.Delete(vaultDir, true); } catch { }
        }
    }
}
