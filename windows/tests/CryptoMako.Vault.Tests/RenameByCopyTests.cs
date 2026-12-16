using System.Text;
using CryptoMako.CfApi;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>Rename/move = copy ciphertext to the new encrypted name, then delete the old one.</summary>
public sealed class RenameByCopyTests : IDisposable
{
    private readonly string _vault = Path.Combine(Path.GetTempPath(), "cm-rename-" + Guid.NewGuid().ToString("N"));
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
    private static string Password => File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "PASSWORD")).TrimEnd('\n', '\r');

    public RenameByCopyTests() => CopyTree(Path.Combine(RepoRoot, "fixtures", "vault"), _vault);
    public void Dispose() { try { Directory.Delete(_vault, true); } catch { } }

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var d in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, d)));
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(dst, Path.GetRelativePath(src, f)), true);
    }

    private string PathOf(string key) => Path.Combine(_vault, key.Replace('/', Path.DirectorySeparatorChar));

    private static string LongName(string prefix) => prefix + new string('n', 180) + ".txt";

    [Fact]
    public async Task File_rename_copies_ciphertext_bytes_and_removes_old_object()
    {
        await using var session = VaultSession.UnlockLocal(_vault, Password);
        var node = await session.PutFileAsync("", "orig.txt", Encoding.UTF8.GetBytes("payload"));
        var before = await File.ReadAllBytesAsync(PathOf(node.CiphertextKey));

        var renamed = await session.RenameAsync("/orig.txt", "/moved.txt");
        Assert.False(File.Exists(PathOf(node.CiphertextKey)));
        Assert.Equal(before, await File.ReadAllBytesAsync(PathOf(renamed.CiphertextKey)));
        Assert.Equal("payload", Encoding.UTF8.GetString(await session.CatAsync("/moved.txt")));
        var names = await session.ListFileNamesAsync("");
        Assert.Contains("moved.txt", names);
        Assert.DoesNotContain("orig.txt", names);
    }

    [Fact]
    public async Task Shortened_file_move_copies_contents_and_moves_name_c9s()
    {
        await using var session = VaultSession.UnlockLocal(_vault, Password);
        var dir = await session.CreateDirectoryAsync("", "sub");
        var longName = LongName("long-");
        var node = await session.PutFileAsync("", longName, Encoding.UTF8.GetBytes("big name"));
        Assert.EndsWith(".c9s", node.CipherName);
        var oldFolder = node.CiphertextKey[..^"contents.c9r".Length];
        var before = await File.ReadAllBytesAsync(PathOf(node.CiphertextKey));

        var moved = await session.RenameAsync("/" + longName, "/sub/" + longName);
        Assert.False(File.Exists(PathOf(oldFolder + "contents.c9r")));
        Assert.False(File.Exists(PathOf(oldFolder + "name.c9s")));
        Assert.Equal(before, await File.ReadAllBytesAsync(PathOf(moved.CiphertextKey)));
        var newFolder = moved.CiphertextKey[..^"contents.c9r".Length];
        Assert.True(File.Exists(PathOf(newFolder + "name.c9s")));
        Assert.Equal("big name", Encoding.UTF8.GetString(await session.CatAsync("/sub/" + longName)));
        Assert.DoesNotContain(longName, await session.ListFileNamesAsync(""));
        Assert.NotNull(dir.DirId);
    }

    [Fact]
    public async Task Folder_rename_moves_only_dir_c9r_bytes_and_keeps_contents()
    {
        await using var session = VaultSession.UnlockLocal(_vault, Password);
        var dir = await session.CreateDirectoryAsync("", "folder");
        await session.PutFileAsync(dir.DirId!, "inside.txt", Encoding.UTF8.GetBytes("inside"));
        var child = await session.CreateDirectoryAsync(dir.DirId!, "child");
        await session.PutFileAsync(child.DirId!, "deep.txt", Encoding.UTF8.GetBytes("deep"));
        var markerBefore = await File.ReadAllBytesAsync(PathOf(dir.CiphertextKey));
        var contentFilesBefore = Directory.GetFiles(_vault, "*", SearchOption.AllDirectories)
            .Where(p => !p.StartsWith(PathOf(dir.CiphertextKey[..^"dir.c9r".Length]) , StringComparison.OrdinalIgnoreCase))
            .ToDictionary(p => p, p => File.ReadAllBytes(p), StringComparer.OrdinalIgnoreCase);

        var renamed = await session.RenameAsync("/folder", "/renamed");

        Assert.False(File.Exists(PathOf(dir.CiphertextKey)));
        Assert.Equal(markerBefore, await File.ReadAllBytesAsync(PathOf(renamed.CiphertextKey)));
        Assert.Equal(dir.DirId, renamed.DirId);
        // Nothing under the content directories changed.
        foreach (var (p, bytes) in contentFilesBefore)
        {
            if (p.Equals(PathOf(renamed.CiphertextKey), StringComparison.OrdinalIgnoreCase)) continue;
            Assert.True(File.Exists(p), "missing " + p);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(p));
        }
        Assert.Equal("inside", Encoding.UTF8.GetString(await session.CatAsync("/renamed/inside.txt")));
        Assert.Equal("deep", Encoding.UTF8.GetString(await session.CatAsync("/renamed/child/deep.txt")));
        Assert.DoesNotContain("folder", await session.ListFileNamesAsync(""));
    }

    [Fact]
    public async Task Folder_rename_to_existing_name_fails_and_changes_nothing()
    {
        await using var session = VaultSession.UnlockLocal(_vault, Password);
        var dir = await session.CreateDirectoryAsync("", "a");
        await session.CreateDirectoryAsync("", "b");
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RenameAsync("/a", "/b"));
        Assert.True(File.Exists(PathOf(dir.CiphertextKey)));
    }

    [Fact]
    public async Task CfApi_rename_callback_renames_file_and_folder_by_copy()
    {
        await using var session = VaultSession.UnlockLocal(_vault, Password);
        var f = await session.PutFileAsync("", "cf-a.txt", Encoding.UTF8.GetBytes("cf"));
        var fBytes = await File.ReadAllBytesAsync(PathOf(f.CiphertextKey));
        Assert.True(CloudFilesProvider.TryRenameInVault(session, "/cf-a.txt", "/cf-b.txt"));
        var fNew = await session.StatAsync("/cf-b.txt");
        Assert.Equal(fBytes, await File.ReadAllBytesAsync(PathOf(fNew.CiphertextKey)));
        Assert.False(File.Exists(PathOf(f.CiphertextKey)));

        var d = await session.CreateDirectoryAsync("", "cf-dir");
        await session.PutFileAsync(d.DirId!, "x.txt", Encoding.UTF8.GetBytes("x"));
        var dBytes = await File.ReadAllBytesAsync(PathOf(d.CiphertextKey));
        Assert.True(CloudFilesProvider.TryRenameInVault(session, "/cf-dir", "/cf-dir2"));
        var dNew = await session.StatAsync("/cf-dir2");
        Assert.Equal(dBytes, await File.ReadAllBytesAsync(PathOf(dNew.CiphertextKey)));
        Assert.False(File.Exists(PathOf(d.CiphertextKey)));
        Assert.Equal("x", Encoding.UTF8.GetString(await session.CatAsync("/cf-dir2/x.txt")));
    }
}
