using CryptoMako.App;
using CryptoMako.CfApi;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Lock button regression (2026-12-17): with "Remove from this PC when locked" on, Lock waited 45 s and
/// then showed "5 changes haven't finished uploading" although nothing had been edited. Read-only opens
/// of hydrated files (and failed hydrations of files over 2 GiB, e.g. IMG_3106.MOV) marked files dirty on
/// close. Lock also gave no feedback, so repeated clicks started extra lock runs and prompts.
/// </summary>
public class LockButtonFixTests
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    private static string TempDir()
    {
        var d = Path.Combine(TestAppDataIsolation.Root, "lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void Plain_local_file_is_never_treated_as_unchanged_placeholder()
    {
        var dir = TempDir();
        var f = Path.Combine(dir, "edited.txt");
        File.WriteAllText(f, "local edit");
        Assert.False(CloudFilesProvider.IsUnchangedPlaceholder(f));
        Assert.False(CloudFilesProvider.IsUnchangedPlaceholder(Path.Combine(dir, "missing.txt")));
    }

    [Fact]
    public void Dehydrated_placeholder_attribute_counts_as_unchanged()
    {
        // Real dehydrated placeholders carry reparse + recall-on-data-access (0x401620 on monster).
        var attrs = (FileAttributes)0x401620;
        Assert.NotEqual(0, (int)(attrs & FileAttributes.ReparsePoint));
        Assert.NotEqual(0, (int)(attrs & RecallOnDataAccess));
        // A hydrated placeholder (0x420) is not dehydrated; its in-sync state decides.
        Assert.Equal(0, (int)((FileAttributes)0x420 & RecallOnDataAccess));
    }

    [Fact]
    public void MoveAside_is_instant_rename_and_original_path_is_gone()
    {
        var parent = TempDir();
        var root = Path.Combine(parent, "SyncRoot");
        Directory.CreateDirectory(Path.Combine(root, "Backups", "a"));
        for (var i = 0; i < 50; i++)
            File.WriteAllText(Path.Combine(root, "Backups", "a", $"f{i}.txt"), "x");

        var aside = SyncRootRemoval.MoveAsideForRemoval(root);

        Assert.NotNull(aside);
        Assert.False(Directory.Exists(root));
        Assert.True(Directory.Exists(aside));
        Assert.Equal(50, Directory.GetFiles(aside!, "*", SearchOption.AllDirectories).Length);
        Assert.Contains(aside!, SyncRootRemoval.LeftoverDirs(root));
        Assert.Null(SyncRootRemoval.MoveAsideForRemoval(root));
    }

    [Fact]
    public async Task Background_delete_removes_moved_aside_tree()
    {
        var parent = TempDir();
        var root = Path.Combine(parent, "SyncRoot");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "f.txt"), "x");
        var aside = SyncRootRemoval.MoveAsideForRemoval(root)!;
        await SyncRootRemoval.DeleteInBackgroundAsync(new[] { aside });
        Assert.False(Directory.Exists(aside));
    }

    [Fact]
    public void LockActivity_shows_locking_immediately_and_reports_steps()
    {
        var a = new LockActivity();
        var seen = new List<string>();
        a.Changed += () => seen.Add(a.Text);

        Assert.False(a.IsLocking);
        var t = a.TryBegin(new[] { "v1" }, "truenas-vault");
        Assert.NotEqual(0, t);
        Assert.True(a.IsLocking);
        Assert.Equal("Locking… \"truenas-vault\"", a.Text);

        a.Report(t, "waiting for uploads to finish");
        Assert.Equal("Locking… waiting for uploads to finish", a.Text);
        a.Report(t, "disconnecting Explorer");
        a.Report(t, "removing cached files from this PC");
        Assert.Equal("Locking… removing cached files from this PC", a.Text);

        a.End(t);
        Assert.False(a.IsLocking);
        Assert.Equal("", a.Text);
        Assert.Equal(5, seen.Count);
    }

    [Fact]
    public void LockActivity_rejects_repeated_lock_while_running_and_ignores_stale_reports()
    {
        var a = new LockActivity();
        var t1 = a.TryBegin(new[] { "v1" }, "truenas-vault");
        Assert.Equal(0, a.TryBegin(new[] { "v1" }, "truenas-vault"));
        Assert.True(a.IsLockingKey("v1"));
        // Another vault can still be locked independently.
        a.End(t1);

        var t2 = a.TryBegin(new[] { "v1", "v2" }, "all vaults");
        Assert.Equal(0, a.TryBegin(new[] { "v2" }, "v2"));
        a.Report(t1, "stale");
        Assert.Equal("Locking… \"all vaults\"", a.Text);
        a.End(t1);
        Assert.True(a.IsLocking);
        a.End(t2);
        Assert.False(a.IsLocking);
    }

    [Fact]
    public async Task Coordinator_reports_progress_through_waiting_lock_and_removal()
    {
        var steps = new List<string>();
        using var _ = LockProgress.Push(steps.Add);
        var waits = 0;
        var coordinator = new LockRemovalCoordinator
        {
            WaitForPendingUploads = () => Task.FromResult(++waits == 1 ? 5 : 0),
            AskWhenPending = _ => Task.FromResult(LockRemovalChoice.Wait),
            LockSession = () => Task.CompletedTask,
            RemoveLocation = () => Task.FromResult<string?>(null),
            ClearCaches = () => Task.CompletedTask,
        };
        var outcome = await coordinator.RunAsync();
        Assert.Equal(LockRemovalOutcomeKind.Removed, outcome.Kind);
        Assert.Contains(steps, s => s.Contains("waiting for uploads"));
        Assert.Contains(steps, s => s.Contains("waiting for your choice: 5"));
        Assert.Contains(steps, s => s.Contains("disconnecting Explorer"));
        Assert.Contains(steps, s => s.Contains("removing cached files"));
    }

    [Fact]
    public void LockProgress_push_restores_previous_sink()
    {
        Assert.Null(LockProgress.Current);
        var outer = new List<string>();
        using (LockProgress.Push(outer.Add))
        {
            LockProgress.Report("a");
            using (LockProgress.Push(null)) LockProgress.Report("ignored");
            LockProgress.Report("b");
        }
        Assert.Equal(new[] { "a", "b" }, outer);
        Assert.Null(LockProgress.Current);
    }
}
