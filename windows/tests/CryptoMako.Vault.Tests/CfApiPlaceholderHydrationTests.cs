#pragma warning disable CA1416 // Windows-only; every test returns early on other OSes.
using System.Text;
using CryptoMako.CfApi;
using Xunit;
using Xunit.Abstractions;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Placeholder creation, hydration and nested enumeration through the real Cloud Files filter,
/// driven from another process like Explorer. Throwaway roots only (see <see cref="TestSyncRoot"/>).
/// </summary>
public sealed class CfApiPlaceholderHydrationTests
{
    private readonly ITestOutputHelper _out;
    public CfApiPlaceholderHydrationTests(ITestOutputHelper output) => _out = output;

    private static readonly string LongName = new string('n', 220) + ".txt";

    [Fact]
    public async Task Root_placeholders_cover_unicode_and_long_names_and_start_dehydrated()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        var names = Directory.GetFileSystemEntries(t.Root).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        foreach (var expected in new[] { "bin", "notes", "hello.txt", "café résumé.txt" })
            Assert.Contains(expected, names);
        Assert.Contains(names, n => n!.StartsWith("nnnnnnnnnn", StringComparison.Ordinal) && n.Length > 150);

        foreach (var n in names)
            Assert.Equal(true, CloudFilesProvider.IsPlaceholder(Path.Combine(t.Root, n!)));
        // Files are on-demand: offline/recall attribute until read.
        var attrs = File.GetAttributes(t.Fs("hello.txt"));
        _out.WriteLine("hello attrs " + attrs);
        Assert.True((attrs & (FileAttributes.Offline | (FileAttributes)0x00400000)) != 0, "expected a dehydrated placeholder: " + attrs);
        Assert.True(Directory.Exists(t.Fs("notes")));
    }

    [Theory]
    [InlineData("/hello.txt")]
    [InlineData("/café résumé.txt")]
    [InlineData("/notes/todo.md")]
    public async Task Cross_process_read_hydrates_exact_content(string vaultPath)
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        var expected = Encoding.UTF8.GetString(await t.Session.CatAsync(vaultPath)).Trim();
        var fs = t.Fs(vaultPath.TrimStart('/').Split('/'));
        var r = TestSyncRoot.CrossProcessRead(fs);
        _out.WriteLine(r);
        Assert.StartsWith("READ OK", r);
        Assert.EndsWith(expected.Replace("\n", " | "), r.Replace("\r", ""));
        Assert.Equal(true, CloudFilesProvider.IsPlaceholder(fs));
        Assert.Equal(expected, File.ReadAllText(fs).Trim());
    }

    [Fact]
    public async Task Long_name_and_binary_files_hydrate_byte_for_byte()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        var longFs = Directory.GetFiles(t.Root).Single(f => Path.GetFileName(f).Length > 150);
        var longVault = "/" + Path.GetFileName(longFs);
        Assert.Equal(await t.Session.CatAsync(longVault), File.ReadAllBytes(longFs));
        Assert.Contains("tiny.png", TestSyncRoot.CrossProcessList(t.Fs("bin")));
        Assert.Contains("READ OK", TestSyncRoot.CrossProcessRead(t.Fs("bin", "tiny.png")));
        Assert.Equal(await t.Session.CatAsync("/bin/tiny.png"), File.ReadAllBytes(t.Fs("bin", "tiny.png")));
    }

    [Fact]
    public async Task Recursive_populate_creates_nested_placeholders()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync(populate: false);
        var created = await t.Provider.PopulateRootPlaceholdersAsync(recursive: true);
        Assert.True(created >= 6, "created " + created);
        Assert.True(File.Exists(t.Fs("notes", "todo.md")));
        Assert.True(File.Exists(t.Fs("bin", "tiny.png")));
        Assert.Equal(true, CloudFilesProvider.IsPlaceholder(t.Fs("notes", "todo.md")));
    }

    [Fact]
    public async Task Nested_folders_list_cross_process_at_every_level_without_1921_or_handle_growth()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync(populate: false);
        // Build a deeper tree in the (temp) vault copy before the root is seeded.
        var levels = new[] { "deep", "level 2", "nível 3", "level-4" };
        var path = "";
        foreach (var l in levels)
        {
            path += "/" + l;
            await t.Session.PutAtCleartextPathAsync(path + "/file-" + l.Replace(' ', '_') + ".txt", Encoding.UTF8.GetBytes("at " + path));
        }
        await t.Provider.PopulateRootPlaceholdersAsync(recursive: false);

        // Warm up once (first-use allocations do not count as a leak).
        TestSyncRoot.CrossProcessList(t.Fs("deep"));
        var before = TestSyncRoot.ProcessHandleCount();
        var fsDir = t.Root;
        var vaultDir = "";
        foreach (var l in levels)
        {
            fsDir = Path.Combine(fsDir, l);
            vaultDir += "/" + l;
            for (var i = 0; i < 2; i++)
            {
                var r = TestSyncRoot.CrossProcessList(fsDir);
                _out.WriteLine(l + " #" + i + ": " + r);
                Assert.Contains("LIST OK", r);
                Assert.DoesNotContain("0x80131501", r);
                Assert.Contains("file-" + l.Replace(' ', '_') + ".txt", r);
            }
        }
        Thread.Sleep(300);
        var after = TestSyncRoot.ProcessHandleCount();
        _out.WriteLine($"handles {before} -> {after}");
        Assert.True(after - before < 150, $"provider handle growth {before} -> {after}");

        // Hydrate the deepest file from another process.
        var deepest = Path.Combine(fsDir, "file-level-4.txt");
        Assert.Contains("READ OK", TestSyncRoot.CrossProcessRead(deepest));
        Assert.Equal("at " + vaultDir, File.ReadAllText(deepest));
    }

    [Fact]
    public async Task Remote_additions_appear_after_refresh()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        Assert.Contains("todo.md", TestSyncRoot.CrossProcessList(t.Fs("notes")));
        await using (var remote = t.OpenRemote())
        {
            await remote.PutAtCleartextPathAsync("/notes/from-other-device.txt", Encoding.UTF8.GetBytes("remote"));
            await remote.PutAtCleartextPathAsync("/remote-root.txt", Encoding.UTF8.GetBytes("remote root"));
        }
        await t.Provider.RefreshDirectoryAsync("/notes");
        await t.Provider.RefreshDirectoryAsync("/");
        Assert.Contains("from-other-device.txt", TestSyncRoot.CrossProcessList(t.Fs("notes")));
        Assert.Contains("remote-root.txt", TestSyncRoot.CrossProcessList(t.Root));
        Assert.EndsWith("remote root", TestSyncRoot.CrossProcessRead(t.Fs("remote-root.txt")));
    }
}
