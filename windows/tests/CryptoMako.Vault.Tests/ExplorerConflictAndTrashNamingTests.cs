using System.Globalization;
using CryptoMako.CfApi;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Conflict-copy and "trash" naming rules for the Explorer integration. Windows has no
/// "CryptoMako Trash" folder (macOS does): Explorer deletes are vault deletes, and a move to the
/// Recycle Bin is a rename out of the sync root, which is refused (fail closed) so Explorer falls
/// back to its permanent-delete confirmation.
/// </summary>
public sealed class ExplorerConflictAndTrashNamingTests
{
    private static readonly DateTime Stamp = new(2026, 12, 16, 9, 5, 0);

    [Theory]
    [InlineData("report.txt", "MONSTER", 0, "report (Conflict from MONSTER 2026-12-16 0905).txt")]
    [InlineData("report.txt", "MONSTER", 1, "report (Conflict from MONSTER 2026-12-16 0905 2).txt")]
    [InlineData("archive.tar.gz", "PC", 0, "archive.tar (Conflict from PC 2026-12-16 0905).gz")]
    [InlineData(".bashrc", "PC", 0, ".bashrc (Conflict from PC 2026-12-16 0905)")]
    [InlineData("Makefile", "PC", 0, "Makefile (Conflict from PC 2026-12-16 0905)")]
    [InlineData("café résumé.txt", "Mónster", 0, "café résumé (Conflict from Mónster 2026-12-16 0905).txt")]
    [InlineData("a.txt", "my/host:1", 0, "a (Conflict from myhost1 2026-12-16 0905).txt")]
    [InlineData("a.txt", "", 0, "a (Conflict from this PC 2026-12-16 0905).txt")]
    public void Conflict_copy_names_follow_the_shared_rule(string name, string device, int attempt, string expected)
    {
        var got = VaultSession.ConflictCopyName(name, device, Stamp, attempt);
        Assert.Equal(expected, got);
        Assert.True(VaultSession.IsConflictCopyName(got));
        Assert.DoesNotContain('/', got);
        Assert.DoesNotContain(':', got);
    }

    [Fact]
    public void Conflict_names_are_culture_independent()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            Assert.Equal("x (Conflict from PC 2026-12-16 0905).md", VaultSession.ConflictCopyName("x.md", "PC", Stamp));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Theory]
    [InlineData("report.txt", false)]
    [InlineData("report (Conflict).txt", false)]
    [InlineData("report (Conflict from PC 2026-12-16).txt", false)]
    [InlineData("report (Conflict from PC 2026-12-16 0905 3).txt", true)]
    public void Conflict_name_detection(string name, bool expected) =>
        Assert.Equal(expected, VaultSession.IsConflictCopyName(name));

    [Theory]
    [InlineData("~$report.docx", true)]
    [InlineData("desktop.ini", true)]
    [InlineData("Thumbs.db", true)]
    [InlineData("save.tmp", true)]
    [InlineData("movie.mkv.crdownload", true)]
    [InlineData("report.docx", false)]
    [InlineData("report (Conflict from PC 2026-12-16 0905).docx", false)]
    [InlineData("$recycle.txt", false)]
    public void Ignored_local_names(string name, bool ignored) =>
        Assert.Equal(ignored, CloudFilesProvider.IsIgnoredLocalName(name));

    [Fact]
    public void Recycle_bin_and_outside_targets_never_map_into_the_vault()
    {
        var root = Path.Combine(Path.GetTempPath(), "cm-trash-map-" + Guid.NewGuid().ToString("N"));
        var drive = Path.GetPathRoot(root)!;
        Assert.Null(CloudFilesProvider.TryMapFsPathToVaultCleartext(root, Path.Combine(drive, "$Recycle.Bin", "S-1-5-21-1", "$RABC123.txt")));
        Assert.Null(CloudFilesProvider.TryMapFsPathToVaultCleartext(root, root + "-sibling" + Path.DirectorySeparatorChar + "a.txt"));
        Assert.Null(CloudFilesProvider.TryMapFsPathToVaultCleartext(root, Path.Combine(root, "..", "escape.txt")));
        Assert.Equal("/sub/$RECYCLE.txt", CloudFilesProvider.TryMapFsPathToVaultCleartext(root, Path.Combine(root, "sub", "$RECYCLE.txt")));
    }

    [Fact]
    public void Mutations_without_a_session_fail_closed()
    {
        Assert.False(CloudFilesProvider.TryRenameInVault(null, "/a.txt", "/b.txt"));
        Assert.False(CloudFilesProvider.TryDeleteFromVault(null, "/a.txt"));
        Assert.Throws<InvalidOperationException>(() => CloudFilesProvider.AcknowledgeMutationOnlyIfRemoteOk(false));
    }

    [Fact]
    public async Task Rename_to_a_name_taken_in_the_vault_or_out_of_the_root_fails_closed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cm-rename-taken-" + Guid.NewGuid().ToString("N"));
        TestSyncRoot.CopyTree(TestSyncRoot.FixtureVault, dir);
        try
        {
            await using var s = VaultSession.UnlockLocal(dir, TestSyncRoot.Password);
            await s.PutAtCleartextPathAsync("/taken.txt", "x"u8.ToArray());
            Assert.False(CloudFilesProvider.TryRenameInVault(s, "/hello.txt", "/taken.txt"));
            var names = await s.ListFileNamesAsync("");
            Assert.Contains("hello.txt", names);
            Assert.Contains("taken.txt", names);
            // Out of the root (Recycle Bin): the mapped target is null → refused.
            Assert.False(CloudFilesProvider.TryRenameInVault(s, "/hello.txt", null));
            Assert.Contains("hello.txt", await s.ListFileNamesAsync(""));
        }
        finally
        {
            TestSyncRoot.TryDeleteTree(dir);
        }
    }
}
