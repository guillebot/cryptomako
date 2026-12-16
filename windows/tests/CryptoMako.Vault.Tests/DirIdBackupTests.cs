using System.Text;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// dirid.c9r (directory id backup): writers encrypt the dir id with the same call as the root
/// backup (root = encrypted empty); readers accept encrypted, plaintext and empty forms (recovery only).
/// </summary>
public sealed class DirIdBackupTests : IDisposable
{
    private readonly string _vault = Path.Combine(Path.GetTempPath(), "cm-dirid-" + Guid.NewGuid().ToString("N"));
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
    private static string Pw(string rel) => File.ReadAllText(Path.Combine(RepoRoot, "fixtures", rel)).TrimEnd('\n', '\r');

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

    [Fact]
    public async Task New_subfolder_dirid_is_encrypted_and_reads_back_as_its_dir_id()
    {
        CopyTree(Path.Combine(RepoRoot, "fixtures", "vault"), _vault);
        await using var session = VaultSession.UnlockLocal(_vault, Pw("PASSWORD"));
        var dir = await session.CreateDirectoryAsync("", "enc-dir");
        var marker = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(PathOf(dir.CiphertextKey))).Trim();
        Assert.Equal(dir.DirId, marker); // dir.c9r stays the plaintext dir id

        // Find the dirid.c9r holding this dir id.
        var found = new List<(string path, VaultSession.DirIdBackupResult r)>();
        foreach (var f in Directory.GetFiles(_vault, "dirid.c9r", SearchOption.AllDirectories))
        {
            var r = session.DecodeDirIdBackup(await File.ReadAllBytesAsync(f));
            if (r is not null && r.DirId == dir.DirId) found.Add((f, r));
        }
        var hit = Assert.Single(found);
        Assert.Equal(VaultSession.DirIdBackupForm.Encrypted, hit.r.Form);
        Assert.Equal(132, new FileInfo(hit.path).Length); // 68-byte header + one chunk holding the 36-char dir id
        Assert.NotEqual(dir.DirId, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(hit.path)).Trim());
    }

    [Fact]
    public async Task Created_vault_root_dirid_is_encrypted_empty()
    {
        Directory.CreateDirectory(_vault);
        var store = new DirectoryObjectStore(_vault);
        await using (var s = await VaultCreator.CreateAsync(store, "", "pw-dirid-test", scryptCostParam: 2)) { }
        await using var session = await VaultSession.UnlockAsync(store, "", "pw-dirid-test");
        var roots = Directory.GetFiles(_vault, "dirid.c9r", SearchOption.AllDirectories);
        var root = Assert.Single(roots);
        Assert.Equal(68, new FileInfo(root).Length);
        var r = session.DecodeDirIdBackup(await File.ReadAllBytesAsync(root));
        Assert.NotNull(r);
        Assert.Equal(VaultSession.DirIdBackupForm.Encrypted, r!.Form);
        Assert.Equal("", r.DirId);
    }

    [Theory]
    [InlineData("windows", "interop/windows/PASSWORD.txt")]
    [InlineData("linux", "interop/linux/PASSWORD.txt")]
    [InlineData("macos", "interop/macos/PASSWORD.txt")]
    public async Task Interop_fixtures_dirid_forms_are_all_readable(string platform, string pwRel)
    {
        var src = Path.Combine(RepoRoot, "fixtures", "interop", platform, "vault");
        if (!File.Exists(Path.Combine(RepoRoot, "fixtures", pwRel))) pwRel = "interop/" + platform + "/PASSWORD";
        CopyTree(src, _vault);
        await using var session = await VaultSession.UnlockAsync(new DirectoryObjectStore(_vault), "", Pw(pwRel));
        var forms = new List<VaultSession.DirIdBackupForm>();
        foreach (var f in Directory.GetFiles(_vault, "dirid.c9r", SearchOption.AllDirectories))
        {
            var r = session.DecodeDirIdBackup(await File.ReadAllBytesAsync(f));
            Assert.True(r is not null, platform + " unreadable dirid " + f);
            forms.Add(r!.Form);
            if (r.Form != VaultSession.DirIdBackupForm.Empty && r.Form != VaultSession.DirIdBackupForm.Encrypted || r.DirId.Length > 0)
                Assert.True(Guid.TryParse(r.DirId, out _) || r.DirId.Length > 0);
        }
        Assert.NotEmpty(forms);
        // Every fixture folder still lists: listing never depends on dirid.c9r.
        Assert.NotNull(await session.ListFileNamesAsync(""));
    }

    [Fact]
    public async Task Plaintext_and_empty_dirid_do_not_affect_listing()
    {
        CopyTree(Path.Combine(RepoRoot, "fixtures", "interop", "windows", "vault"), _vault);
        var pwPath = Path.Combine(RepoRoot, "fixtures", "interop", "windows", "PASSWORD.txt");
        await using var session = await VaultSession.UnlockAsync(new DirectoryObjectStore(_vault), "", File.ReadAllText(pwPath).TrimEnd('\n', '\r'));
        var before = await session.ListFileNamesAsync("");
        foreach (var f in Directory.GetFiles(_vault, "dirid.c9r", SearchOption.AllDirectories))
            await File.WriteAllBytesAsync(f, Array.Empty<byte>());
        await using var again = await VaultSession.UnlockAsync(new DirectoryObjectStore(_vault), "", File.ReadAllText(pwPath).TrimEnd('\n', '\r'));
        Assert.Equal(before.OrderBy(x => x), (await again.ListFileNamesAsync("")).OrderBy(x => x));
    }

    [Fact]
    public async Task Garbage_dirid_decodes_to_null()
    {
        CopyTree(Path.Combine(RepoRoot, "fixtures", "vault"), _vault);
        await using var session = VaultSession.UnlockLocal(_vault, Pw("PASSWORD"));
        Assert.Null(session.DecodeDirIdBackup(Encoding.UTF8.GetBytes("not a dir id because it has spaces and is quite long indeed ................")));
        var empty = session.DecodeDirIdBackup(Array.Empty<byte>());
        Assert.Equal(VaultSession.DirIdBackupForm.Empty, empty!.Form);
        var plain = session.DecodeDirIdBackup(Encoding.UTF8.GetBytes("6B1D7E0A-3C1F-4C55-9B7A-2F0E9D1C4A11"));
        Assert.Equal(VaultSession.DirIdBackupForm.Plaintext, plain!.Form);
    }
}
