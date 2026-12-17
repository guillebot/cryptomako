
using CryptoMako.CfApi;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Unlock did not connect Explorer and Connect Explorer did nothing: a Lock with "Remove from this PC
/// when locked" was deleting ~740k placeholders in place while holding the per-vault shell gate.
/// Removal now renames the tree aside (instant) and deletes it in the background, and a removal that
/// runs after the vault was unlocked again is skipped. Temp folders only; never the live sync root.
/// </summary>
public class ExplorerConnectAfterLockRemovalTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    private static string NewTree(out string parent)
    {
        parent = Path.Combine(Path.GetTempPath(), "cm-connect-fix-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(parent, "SyncRoot");
        Directory.CreateDirectory(Path.Combine(root, "Backups", "MONSTER"));
        File.WriteAllText(Path.Combine(root, "Backups", "MONSTER", "a.txt"), "a");
        File.WriteAllText(Path.Combine(root, "Backups", "b.txt"), "b");
        return root;
    }

    [Fact]
    public void Move_aside_frees_the_sync_root_path_immediately_and_keeps_every_file()
    {
        var root = NewTree(out var parent);
        try
        {
            var aside = SyncRootRemoval.MoveAsideForRemoval(root);
            Assert.NotNull(aside);
            Assert.False(Directory.Exists(root));
            Assert.True(Directory.Exists(aside));
            Assert.StartsWith(root + "-removed-", aside);
            Assert.Equal(2, Directory.GetFiles(aside!, "*", SearchOption.AllDirectories).Length);
            // A new sync root can be created right away for the next connect.
            Directory.CreateDirectory(root);
            Assert.Empty(Directory.GetFileSystemEntries(root));
            Assert.Null(SyncRootRemoval.MoveAsideForRemoval(Path.Combine(parent, "missing")));
        }
        finally { try { Directory.Delete(parent, true); } catch { } }
    }

    [Fact]
    public async Task Background_delete_removes_the_moved_tree_and_leftovers()
    {
        var root = NewTree(out var parent);
        try
        {
            var aside = SyncRootRemoval.MoveAsideForRemoval(root)!;
            var leftover = root + "-dead-010101";
            Directory.CreateDirectory(leftover);
            File.WriteAllText(Path.Combine(leftover, "x.txt"), "x");
            await SyncRootRemoval.DeleteInBackgroundAsync(new[] { aside, leftover }).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(Directory.Exists(aside));
            Assert.False(Directory.Exists(leftover));
        }
        finally { try { Directory.Delete(parent, true); } catch { } }
    }

    [Fact]
    public void Lock_removal_moves_aside_and_skips_when_the_vault_is_unlocked_again()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot, "windows", "src", "CryptoMako.Desktop", "ExplorerViewerController.cs"));
        var start = src.IndexOf("private string? RemoveLocationCore(", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = src.Substring(start, src.IndexOf("private string RemapAside(", start, StringComparison.Ordinal) - start);
        var skip = body.IndexOf("if (_vault.IsUnlocked)", StringComparison.Ordinal);
        var move = body.IndexOf("SyncRootRemoval.MoveAsideForRemoval(_syncRootPath)", StringComparison.Ordinal);
        var unregister = body.IndexOf("provider.UnregisterSyncRoot(_account)", StringComparison.Ordinal);
        Assert.True(skip >= 0, "removal must skip when the vault is unlocked again");
        Assert.True(move > skip, "move aside happens after the unlocked check");
        Assert.True(unregister > move, "move aside happens before unregister (which walks the folder)");
        Assert.Contains("SyncRootRemoval.DeleteInBackgroundAsync(toDelete)", body);
    }

    [Fact]
    public void Connect_recreate_does_not_delete_a_big_tree_in_place_and_logs_when_it_waits()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot, "windows", "src", "CryptoMako.Desktop", "ExplorerViewerController.cs"));
        var start = src.IndexOf("private void HardRecreateSyncRootDirectory()", StringComparison.Ordinal);
        var body = src.Substring(start, src.IndexOf("private void EnsureFreshSyncRootDirectory()", start, StringComparison.Ordinal) - start);
        Assert.Contains("SyncRootRemoval.MoveAsideForRemoval(path)", body);
        Assert.Contains("CfAPI connect waiting: earlier Explorer work", src);
    }
}

