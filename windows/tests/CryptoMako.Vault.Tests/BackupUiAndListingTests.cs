using System.Diagnostics;
using CryptoMako.App;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

public class BackupUiAndListingTests
{
    [Fact]
    public void LogBuffer_appends_in_order_and_keeps_only_newest_lines()
    {
        var log = new LogBuffer(maxLines: 3);
        log.Append("a");
        log.Append("b");
        Assert.Equal("a\nb", log.Text);
        log.Append("c");
        log.Append("d");
        Assert.Equal("b\nc\nd", log.Text);
        Assert.Equal(3, log.Count);
        Assert.Equal(4, log.Version);
    }

    [Fact]
    public void LogBuffer_append_cost_does_not_grow_with_log_size()
    {
        var log = new LogBuffer();
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 200_000; i++)
            log.Append($"[{i}] some/backup/file-{i}.bin");
        sw.Stop();
        Assert.Equal(LogBuffer.MaxLines, log.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"appending took {sw.Elapsed}");
    }

    [Fact]
    public void InlineProgress_reports_on_the_calling_thread()
    {
        var caller = Environment.CurrentManagedThreadId;
        var reported = -1;
        IProgress<int> p = new InlineProgress<int>(_ => reported = Environment.CurrentManagedThreadId);
        var t = new Thread(() => p.Report(1));
        t.Start();
        t.Join();
        Assert.NotEqual(-1, reported);
        Assert.NotEqual(caller, reported);
    }

    [Fact]
    public void Listing_text_matches_macos_shape()
    {
        var meta = new VaultMetadata { Format = 8, CipherCombo = "SIV_GCM", ShorteningThreshold = 220, Jti = "abc" };
        var root = VaultListingFormatter.Format(meta, new[] { "Backups/", "hello.txt" }, recursive: false);
        Assert.Equal("format=8\ncombo=SIV_GCM\njti=abc\n\nBackups/\nhello.txt", root);

        var rec = VaultListingFormatter.Format(meta, new[] { "/Backups/", "/Backups/a.txt" }, recursive: true, truncated: true);
        Assert.Equal("format=8\ncombo=SIV_GCM\njti=abc\n\nBackups/\nBackups/a.txt\n… truncated at 2000 entries", rec);

        Assert.Equal("Listed root — 2 vault entries.", VaultListingFormatter.Summary(false, 2));
        Assert.Equal("Listed recursively — 5 vault entries.", VaultListingFormatter.Summary(true, 5));
    }

    [Fact]
    public async Task List_root_and_recursive_work_on_the_fixture_vault()
    {
        var fixture = FindFixture();
        if (fixture is null) return; // fixture not generated on this machine
        var passwordFile = Path.Combine(Path.GetDirectoryName(fixture)!, "PASSWORD");
        if (!File.Exists(passwordFile)) return;
        var session = VaultSession.UnlockLocal(fixture, File.ReadAllText(passwordFile).Trim());
        var root = await session.ListAsync("/", recursive: false);
        Assert.Contains("hello.txt", root);
        var all = await session.ListAsync("/", recursive: true);
        Assert.Contains(all, e => e.EndsWith("notes/todo.md", StringComparison.Ordinal));
        var text = VaultListingFormatter.Format(session.Metadata, root, recursive: false);
        Assert.StartsWith("format=8\n", text);
    }

    private static string? FindFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "fixtures", "vault");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}
