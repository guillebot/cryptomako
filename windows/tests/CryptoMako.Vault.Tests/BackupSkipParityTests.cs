using CryptoMako.App;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Backup skip parity: files already in the vault are skipped even when the local index is
/// missing (restart/kill before the index was saved), changed files are still uploaded, and the
/// index is saved during a run. Uses a disposable copy of the fixture vault.
/// </summary>
public class BackupSkipParityTests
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
        public readonly string Root = Path.Combine(Path.GetTempPath(), "cm-skip-" + Guid.NewGuid().ToString("N"));
        public string Vault => Path.Combine(Root, "vault");
        public string Source => Path.Combine(Root, "src");
        public string State => Path.Combine(Root, "state.json");
        public Temp()
        {
            CopyDir(Fixture, Vault);
            Directory.CreateDirectory(Path.Combine(Source, "sub"));
            for (var i = 0; i < 6; i++) File.WriteAllText(Path.Combine(Source, $"f{i}.txt"), $"file {i}\n");
            File.WriteAllText(Path.Combine(Source, "sub", "b.txt"), "beta\n");
        }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private static readonly AppPreferences Prefs = new()
    {
        SyncSmallPutConcurrency = 2,
        SyncMediumPutConcurrency = 1,
        SyncLargePutConcurrency = 1,
    };

    [Fact]
    public async Task Missing_index_still_skips_files_already_in_the_vault()
    {
        using var t = new Temp();
        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        var engine = new BackupSyncEngine();
        var first = await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        Assert.Equal(7, first.FilesUploaded);

        // Simulate a kill before the index was saved.
        File.Delete(t.State);
        var second = await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        Assert.Equal(0, second.FilesUploaded);
        Assert.Equal(7, second.FilesSkipped);
        Assert.Equal(7, second.FilesSkippedAlreadyInVault);
        // The skipped files are now recorded, so the next run skips from the index.
        var third = await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        Assert.Equal(0, third.FilesUploaded);
        Assert.Equal(7, third.FilesSkipped);
        Assert.Equal(0, third.FilesSkippedAlreadyInVault);
    }

    [Fact]
    public async Task Index_for_another_vault_folder_does_not_hide_changes_and_changed_files_upload()
    {
        using var t = new Temp();
        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        var engine = new BackupSyncEngine();
        await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);

        // Changed content and size: must be uploaded again even though a remote file exists.
        await File.WriteAllTextAsync(Path.Combine(t.Source, "f1.txt"), "file 1 changed and longer\n");
        File.Delete(t.State);
        var again = await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        Assert.Equal(1, again.FilesUploaded);
        Assert.Equal(6, again.FilesSkipped);
        var node = await session.StatAsync("/Backups/MONSTER/Backup/f1.txt");
        Assert.Equal("file 1 changed and longer\n", System.Text.Encoding.UTF8.GetString(await session.CatAsync("/Backups/MONSTER/Backup/f1.txt")));
        Assert.NotNull(node);
    }

    [Fact]
    public async Task Stale_index_entry_with_same_size_but_new_mtime_is_uploaded()
    {
        using var t = new Temp();
        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        var engine = new BackupSyncEngine();
        await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        var p = Path.Combine(t.Source, "f2.txt");
        await File.WriteAllTextAsync(p, "FILE 2\n"); // same length
        File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(5));
        var again = await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        Assert.Equal(1, again.FilesUploaded);
    }

    [Fact]
    public async Task Remote_skip_can_be_turned_off()
    {
        using var t = new Temp();
        await using var session = VaultSession.UnlockLocal(t.Vault, Password);
        var engine = new BackupSyncEngine();
        await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        File.Delete(t.State);
        engine.SkipIfAlreadyInVault = false;
        var again = await engine.SyncAsync(session, t.Source, "MONSTER/Backup", Prefs, syncStatePath: t.State);
        Assert.Equal(7, again.FilesUploaded);
    }

    [Fact]
    public void Persist_policy_matches_macos_thresholds()
    {
        Assert.Equal(512, BackupStatePersistPolicy.PutThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), BackupStatePersistPolicy.TimeThreshold);
        Assert.False(BackupStatePersistPolicy.ShouldPersist(0, TimeSpan.FromMinutes(5)));
        Assert.False(BackupStatePersistPolicy.ShouldPersist(10, TimeSpan.FromSeconds(5)));
        Assert.True(BackupStatePersistPolicy.ShouldPersist(512, TimeSpan.Zero));
        Assert.True(BackupStatePersistPolicy.ShouldPersist(1, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Snapshot_save_roundtrips()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cm-snap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "s.json");
            var s = new BackupSyncState();
            s.Files["A/x"] = new BackupFileFingerprint { Size = 3, ContentModificationUtcTicks = 5 };
            s.SaveSnapshotToFile(path, new object());
            var loaded = BackupSyncState.LoadFromFile(path);
            Assert.Equal(3, loaded.Files["A/x"].Size);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Counters_label_uses_macos_wording()
    {
        var u = new BackupSyncProgressUpdate
        {
            Phase = "uploading",
            WalkFinished = true,
            FilesScanned = 100,
            FilesSkipped = 90,
            FilesTotal = 10,
            FilesDone = 4,
            BytesScanned = 100_000,
            BytesTotal = 10_000,
            BytesDone = 4_000,
            FilesFailed = 2,
        };
        var label = MainViewModel.BuildBackupCountersLabel(u);
        Assert.StartsWith("Discovered 100 = Skipped 90 (", label);
        Assert.Contains("+ To upload 10 (", label);
        Assert.Contains("Uploaded 4 (", label);
        Assert.Contains("Remaining 6 files", label);
        Assert.EndsWith("2 failed", label);
    }
}
