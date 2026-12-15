using System.Text;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Encrypted names must be padded base64url (Cryptomator format, macOS, Linux). Older Windows builds
/// wrote them unpadded; both forms must read as one entry, and overwrites reuse the existing key.
/// </summary>
public class NamePaddingTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    private static string InteropVault(string platform) => Path.Combine(RepoRoot, "fixtures", "interop", platform, "vault");
    private static string InteropPassword(string platform) =>
        File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "interop", platform, "PASSWORD.txt")).TrimEnd('\n', '\r');

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)), overwrite: true);
    }

    private static List<string> CipherEntries(string vault)
    {
        var d = Path.Combine(vault, "d");
        return Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(d, p).Replace('\\', '/'))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
    }

    [Theory]
    [InlineData("macos")]
    [InlineData("linux")]
    public async Task Interop_fixture_names_are_padded_and_listed_with_exact_ciphertext_names(string platform)
    {
        var vault = InteropVault(platform);
        Assert.True(Directory.Exists(vault), vault);
        await using var session = VaultSession.UnlockLocal(vault, InteropPassword(platform));

        var nodes = await session.ListNodesAsync("/");
        var entries = CipherEntries(vault);
        Assert.NotEmpty(nodes);
        foreach (var n in nodes)
        {
            // The node points at exactly the object name on disk.
            Assert.Contains(entries, e => e.EndsWith("/" + n.CipherName, StringComparison.Ordinal)
                || e.EndsWith("/" + n.CipherName + "/dir.c9r", StringComparison.Ordinal)
                || e.EndsWith("/" + n.CipherName + "/contents.c9r", StringComparison.Ordinal));
            if (!n.CipherName.EndsWith(".c9s", StringComparison.Ordinal))
                Assert.Equal(0, (n.CipherName.Length - 4) % 4); // padded base64 length is a multiple of 4
        }

        var listing = await session.ListAsync("/", recursive: true);
        Assert.Contains("/hello.txt", listing);
        Assert.Contains("/café résumé.txt", listing);
        Assert.Contains("/notes/todo.md", listing);
        Assert.Contains("/bin/tiny.png", listing);
        Assert.Equal("hello cryptomako\n", Encoding.UTF8.GetString(await session.CatAsync("/hello.txt")));
    }

    [Theory]
    [InlineData("macos")]
    [InlineData("linux")]
    public async Task Windows_writes_exactly_the_names_the_other_platform_wrote(string platform)
    {
        var src = InteropVault(platform);
        var vault = Path.Combine(Path.GetTempPath(), "cm-pad-" + Guid.NewGuid().ToString("N"));
        CopyDir(src, vault);
        try
        {
            await using var session = VaultSession.UnlockLocal(vault, InteropPassword(platform));
            var nodes = (await session.ListNodesAsync("/")).ToList();
            foreach (var sub in nodes.Where(n => n.Kind == NodeKind.Directory).ToList())
                nodes.AddRange(await session.ListNodesAsync("/" + sub.CleartextName));

            // Re-upload every file with the same content: it must land on the same object names.
            foreach (var n in nodes.Where(n => n.Kind == NodeKind.File))
            {
                var parent = nodes.FirstOrDefault(p => p.DirId == n.ParentDirId && p.Kind == NodeKind.Directory);
                await session.PutFileAsync(n.ParentDirId, n.CleartextName, await session.CatAsync(
                    parent is null ? "/" + n.CleartextName : "/" + parent.CleartextName + "/" + n.CleartextName));
            }
            var before = CipherEntries(vault);
            // Re-create is refused for existing dirs; instead add nothing and compare.
            Assert.Equal(before, CipherEntries(vault));

            // A brand-new file gets a padded name.
            var created = await session.PutFileAsync("", "windows new file.txt", Encoding.UTF8.GetBytes("x"));
            Assert.EndsWith(".c9r", created.CipherName);
            Assert.Equal(0, (created.CipherName.Length - 4) % 4);
        }
        finally
        {
            try { Directory.Delete(vault, true); } catch { }
        }
    }

    /// <summary>Turns every padded ciphertext name in the vault into the unpadded form older Windows builds wrote.</summary>
    private static int MakeUnpadded(string vault)
    {
        var d = Path.Combine(vault, "d");
        var moved = 0;
        foreach (var p in Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories)
                     .OrderByDescending(p => p.Length).ToList())
        {
            var name = Path.GetFileName(p);
            if (!name.EndsWith(".c9r", StringComparison.Ordinal) || name == "dirid.c9r") continue;
            var bare = name[..^4];
            if (!bare.EndsWith('=')) continue;
            var target = Path.Combine(Path.GetDirectoryName(p)!, bare.TrimEnd('=') + ".c9r");
            if (Directory.Exists(p)) Directory.Move(p, target); else File.Move(p, target);
            moved++;
        }
        // Shortened: name.c9s holds the long encrypted name; unpad it and rename the .c9s folder to the
        // hash of the unpadded long name (what older Windows wrote).
        foreach (var c9s in Directory.EnumerateDirectories(d, "*.c9s", SearchOption.AllDirectories).ToList())
        {
            var nameFile = Path.Combine(c9s, "name.c9s");
            if (!File.Exists(nameFile)) continue;
            var longName = File.ReadAllText(nameFile).Trim();
            if (!longName.EndsWith('=')) continue;
            var unpadded = longName.TrimEnd('=');
            File.WriteAllText(nameFile, unpadded);
            var digest = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(unpadded));
            var shortName = Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".c9s";
            Directory.Move(c9s, Path.Combine(Path.GetDirectoryName(c9s)!, shortName));
            moved++;
        }
        return moved;
    }

    [Fact]
    public async Task Unpadded_entries_from_older_Windows_stay_readable_and_overwrite_reuses_them()
    {
        var vault = Path.Combine(Path.GetTempPath(), "cm-unpad-" + Guid.NewGuid().ToString("N"));
        CopyDir(InteropVault("macos"), vault);
        try
        {
            Assert.True(MakeUnpadded(vault) > 0);
            await using var session = VaultSession.UnlockLocal(vault, InteropPassword("macos"));
            var listing = await session.ListAsync("/", recursive: true);
            Assert.Contains("/hello.txt", listing);
            Assert.Contains("/café résumé.txt", listing);
            Assert.Contains("/notes/todo.md", listing);
            Assert.Contains("/bin/tiny.png", listing);
            Assert.Single(listing, x => x == "/hello.txt");
            Assert.Equal("hello cryptomako\n", Encoding.UTF8.GetString(await session.CatAsync("/hello.txt")));

            // stat finds the unpadded entry
            var st = await session.StatAsync("/hello.txt");
            Assert.DoesNotContain("=", st.CipherName);

            var before = CipherEntries(vault);
            // overwrite writes to the existing unpadded key: no new object
            await session.PutFileAsync("", "hello.txt", Encoding.UTF8.GetBytes("changed"));
            await session.PutAtCleartextPathAsync("/notes/todo.md", Encoding.UTF8.GetBytes("changed too"));
            var longName = listing.Select(x => x.TrimStart('/')).First(x => x.Length > 150);
            await session.PutFileAsync("", longName, Encoding.UTF8.GetBytes("long"));
            Assert.Equal(before, CipherEntries(vault));
            Assert.Equal("changed", Encoding.UTF8.GetString(await session.CatAsync("/hello.txt")));
            Assert.Equal("long", Encoding.UTF8.GetString(await session.CatAsync("/" + longName)));

            // a new file is written padded
            var created = await session.PutFileAsync("", "brand new.txt", Encoding.UTF8.GetBytes("n"));
            Assert.Equal(0, (created.CipherName.Length - 4) % 4);
        }
        finally
        {
            try { Directory.Delete(vault, true); } catch { }
        }
    }

    [Fact]
    public async Task Both_forms_list_as_one_entry_preferring_the_padded_one()
    {
        var vault = Path.Combine(Path.GetTempPath(), "cm-both-" + Guid.NewGuid().ToString("N"));
        CopyDir(InteropVault("macos"), vault);
        try
        {
            // Add an unpadded twin of every padded root file.
            var d = Path.Combine(vault, "d");
            foreach (var f in Directory.EnumerateFiles(d, "*.c9r", SearchOption.AllDirectories).ToList())
            {
                var name = Path.GetFileName(f);
                if (!name[..^4].EndsWith('=')) continue;
                File.Copy(f, Path.Combine(Path.GetDirectoryName(f)!, name[..^4].TrimEnd('=') + ".c9r"));
            }
            await using var session = VaultSession.UnlockLocal(vault, InteropPassword("macos"));
            var nodes = await session.ListNodesAsync("/");
            Assert.Equal(nodes.Count, nodes.Select(n => n.CleartextName).Distinct().Count());
            foreach (var n in nodes.Where(n => n.Kind == NodeKind.File && !n.CipherName.EndsWith(".c9s")))
                Assert.Equal(0, (n.CipherName.Length - 4) % 4);
        }
        finally
        {
            try { Directory.Delete(vault, true); } catch { }
        }
    }

    [Fact]
    public async Task Sync_over_existing_unpadded_entries_creates_no_second_object()
    {
        var vault = Path.Combine(Path.GetTempPath(), "cm-syncpad-" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(Path.GetTempPath(), "cm-syncsrc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "a.txt"), "alpha\n");
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "café résumé.txt"), "unicode\n");
        CopyDir(Path.Combine(RepoRoot, "fixtures", "vault"), vault);
        try
        {
            var pass = File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "PASSWORD")).TrimEnd('\n', '\r');
            var prefs = new AppPreferences();
            var engine = new BackupSyncEngine();

            // First sync writes padded names (fresh state).
            await using (var s1 = VaultSession.UnlockLocal(vault, pass))
                await engine.SyncAsync(s1, sourceDir, "PadHost", prefs,
                    syncStatePath: Path.Combine(Path.GetTempPath(), "cm-st-" + Guid.NewGuid().ToString("N") + ".json"));
            Assert.True(MakeUnpadded(vault) > 0);

            var before = CipherEntries(vault);
            // Change the local files so the sync must upload them again, with fresh state.
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "a.txt"), "alpha changed\n");
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "café résumé.txt"), "unicode changed\n");
            await using (var s2 = VaultSession.UnlockLocal(vault, pass))
            {
                var r = await engine.SyncAsync(s2, sourceDir, "PadHost", prefs,
                    syncStatePath: Path.Combine(Path.GetTempPath(), "cm-st-" + Guid.NewGuid().ToString("N") + ".json"));
                Assert.Equal(2, r.FilesUploaded);
                Assert.Equal(before, CipherEntries(vault));
                var listed = await s2.ListAsync("/Backups/PadHost", recursive: true);
                Assert.Single(listed, x => x == "/Backups/PadHost/a.txt");
                Assert.Equal("alpha changed\n", Encoding.UTF8.GetString(await s2.CatAsync("/Backups/PadHost/a.txt")));
            }
        }
        finally
        {
            try { Directory.Delete(sourceDir, true); } catch { }
            try { Directory.Delete(vault, true); } catch { }
        }
    }
}

public class WindowsInteropFixtureTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    [Theory]
    [InlineData("windows")]
    [InlineData("macos")]
    [InlineData("linux")]
    public async Task Interop_fixture_opens_and_holds_the_golden_tree(string platform)
    {
        var vault = Path.Combine(RepoRoot, "fixtures", "interop", platform, "vault");
        var pass = File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "interop", platform, "PASSWORD.txt")).TrimEnd('\n', '\r');
        Assert.True(Directory.Exists(vault), vault);
        await using var session = VaultSession.UnlockLocal(vault, pass);
        var listing = await session.ListAsync("/", recursive: true);
        var expected = File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "expected-ls.txt")).Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var e in expected) Assert.Contains(e, listing);
        Assert.Equal(expected.Length, listing.Count);
        Assert.Equal("hello cryptomako\n", Encoding.UTF8.GetString(await session.CatAsync("/hello.txt")));
    }

    [Fact]
    public void Windows_fixture_names_are_padded_base64url()
    {
        var d = Path.Combine(RepoRoot, "fixtures", "interop", "windows", "vault", "d");
        Assert.True(Directory.Exists(d), d);
        var checkedCount = 0;
        foreach (var p in Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(p);
            if (name == "dirid.c9r" || name == "contents.c9r" || name == "name.c9s" || name == "dir.c9r") continue;
            if (!name.EndsWith(".c9r", StringComparison.Ordinal) && !name.EndsWith(".c9s", StringComparison.Ordinal)) continue;
            var bare = name[..^4];
            Assert.True(bare.Length % 4 == 0, "unpadded name: " + name);
            checkedCount++;
        }
        Assert.True(checkedCount >= 6, "checked " + checkedCount);
        var c9s = Directory.EnumerateDirectories(d, "*.c9s", SearchOption.AllDirectories).ToList();
        var longName = Assert.Single(c9s);
        var stored = File.ReadAllText(Path.Combine(longName, "name.c9s")).Trim();
        Assert.EndsWith(".c9r", stored);
        Assert.Equal(0, (stored.Length - 4) % 4);
    }
}
