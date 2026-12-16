using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// In-memory conditional store standing in for S3 (S3Settings requires HTTPS, so no local HTTP mock).
/// Records the condition of every conditional put, and can reject conditional headers like a
/// provider that does not support them.
/// </summary>
internal sealed class RecordingConditionalStore : IObjectStore
{
    private readonly DirectoryObjectStore _inner;
    public readonly ConcurrentDictionary<string, List<PutCondition>> Conditions = new(StringComparer.Ordinal);
    public bool RejectConditionalHeaders { get; set; }
    public int RejectedPuts;

    public RecordingConditionalStore(string root) => _inner = new DirectoryObjectStore(root);

    public List<PutCondition> For(string key) => Conditions.TryGetValue(key, out var l) ? l : new List<PutCondition>();

    public Task<string?> PutObjectConditionalAsync(string key, byte[] data, PutCondition condition, CancellationToken ct = default)
    {
        Conditions.GetOrAdd(key, _ => new List<PutCondition>()).Add(condition);
        if (RejectConditionalHeaders && condition.IsConditional)
        {
            Interlocked.Increment(ref RejectedPuts);
            throw new ConditionalRequestsUnsupportedException(501, key);
        }
        return _inner.PutObjectConditionalAsync(key, data, condition, ct);
    }

    public Task<byte[]> GetObjectAsync(string key, CancellationToken ct = default) => _inner.GetObjectAsync(key, ct);
    public Task GetObjectAsync(string key, string destinationPath, CancellationToken ct = default) => _inner.GetObjectAsync(key, destinationPath, ct);
    public Task<ListedObject> HeadObjectAsync(string key, CancellationToken ct = default) => _inner.HeadObjectAsync(key, ct);
    public Task<PrefixListing> ListImmediateAsync(string prefix, CancellationToken ct = default) => _inner.ListImmediateAsync(prefix, ct);
    public Task PutObjectAsync(string key, byte[] data, CancellationToken ct = default) => _inner.PutObjectAsync(key, data, ct);
    public Task PutObjectAsync(string key, string sourceFilePath, CancellationToken ct = default) => _inner.PutObjectAsync(key, sourceFilePath, ct);
    public Task DeleteObjectAsync(string key, CancellationToken ct = default) => _inner.DeleteObjectAsync(key, ct);
}

public class ConditionalUploadTests : IDisposable
{
    private readonly string _vault = Path.Combine(Path.GetTempPath(), "cm-cond-" + Guid.NewGuid().ToString("N"));
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    public ConditionalUploadTests()
    {
        var fixture = Path.Combine(RepoRoot, "fixtures", "vault");
        Directory.CreateDirectory(_vault);
        foreach (var d in Directory.EnumerateDirectories(fixture, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(_vault, Path.GetRelativePath(fixture, d)));
        foreach (var f in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(_vault, Path.GetRelativePath(fixture, f)), true);
    }

    public void Dispose() { try { Directory.Delete(_vault, true); } catch { } }

    private string Password => File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "PASSWORD")).TrimEnd('\n', '\r');

    private string PathOf(string key) => Path.Combine(_vault, key.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Another writer replaces the object; the new mtime changes the local ETag.</summary>
    private async Task RemoteReplaceAsync(string key, string text)
    {
        await File.WriteAllBytesAsync(PathOf(key), Encoding.UTF8.GetBytes(text));
        File.SetLastWriteTimeUtc(PathOf(key), DateTime.UtcNow.AddMinutes(1));
    }

    private async Task<string> ETagAsync(RecordingConditionalStore store, string key) =>
        ConditionalPut.NormalizeETag((await store.HeadObjectAsync(key)).ETag)!;

    [Fact]
    public async Task New_file_is_create_only_and_overwrite_matches_the_download_etag()
    {
        var store = new RecordingConditionalStore(_vault);
        await using var session = await VaultSession.UnlockAsync(store, "", Password);
        session.ConflictDeviceName = "MONSTER";
        session.ConflictClock = () => new DateTime(2026, 12, 15, 19, 5, 0);

        var created = await session.PutFileAsync("", "fresh.txt", Encoding.UTF8.GetBytes("one"));
        Assert.True(store.For(created.CiphertextKey).Last().IfNoneMatchAny);

        // Download records the ETag; overwrite sends If-Match with it.
        Assert.Equal("one", Encoding.UTF8.GetString(await session.CatAsync("/fresh.txt")));
        var etag = await ETagAsync(store, created.CiphertextKey);
        await session.PutFileAsync("", "fresh.txt", Encoding.UTF8.GetBytes("two"));
        Assert.Equal(etag, store.For(created.CiphertextKey).Last().IfMatchETag);
        Assert.Equal("two", Encoding.UTF8.GetString(await session.CatAsync("/fresh.txt")));
        Assert.Empty(session.ConflictCopies);
    }

    [Fact]
    public async Task Remote_change_after_download_keeps_server_copy_and_writes_conflict_copy()
    {
        var store = new RecordingConditionalStore(_vault);
        await using var session = await VaultSession.UnlockAsync(store, "", Password);
        session.ConflictDeviceName = "MON/STER:";
        session.ConflictClock = () => new DateTime(2026, 12, 15, 19, 5, 0);
        await session.CatAsync("/hello.txt");
        var node = await session.StatAsync("/hello.txt");

        await RemoteReplaceAsync(node.CiphertextKey, "server wins");

        var written = await session.PutAtCleartextPathAsync("/hello.txt", Encoding.UTF8.GetBytes("my edit"));
        Assert.Equal("hello (Conflict from MONSTER 2026-12-15 1905).txt", written.CleartextName);
        Assert.Equal("server wins", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(PathOf(node.CiphertextKey))));
        Assert.Equal("my edit", Encoding.UTF8.GetString(await session.CatAsync("/" + written.CleartextName)));
        var hello = (await session.ListNodesAsync("/")).Single(n => n.CleartextName == "hello.txt");
        Assert.True(store.For(written.CiphertextKey).Last().IfNoneMatchAny);
        Assert.Single(session.ConflictCopies);
    }

    [Fact]
    public async Task Listing_etag_is_used_when_file_was_not_downloaded()
    {
        var store = new RecordingConditionalStore(_vault);
        await using var session = await VaultSession.UnlockAsync(store, "", Password);
        var node = (await session.ListNodesAsync("/")).First(n => n.CleartextName == "hello.txt");
        var listedETag = await ETagAsync(store, node.CiphertextKey);
        await RemoteReplaceAsync(node.CiphertextKey, "remote");
        var written = await session.PutFileAsync("", "hello.txt", Encoding.UTF8.GetBytes("local"));
        Assert.Contains("(Conflict from ", written.CleartextName);
        Assert.Equal(listedETag, store.For(node.CiphertextKey).First(c => c.IfMatchETag is not null).IfMatchETag);
        Assert.Equal("remote", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(PathOf(node.CiphertextKey))));
    }

    [Fact]
    public async Task Provider_rejecting_conditional_headers_falls_back_to_head_compare()
    {
        var store = new RecordingConditionalStore(_vault) { RejectConditionalHeaders = true };
        await using var session = await VaultSession.UnlockAsync(store, "", Password);
        session.ConflictDeviceName = "PC";
        var node = await session.StatAsync("/hello.txt");
        await session.CatAsync("/hello.txt");

        // unchanged remotely: fallback HEAD sees same ETag, overwrite succeeds
        await session.PutFileAsync("", "hello.txt", Encoding.UTF8.GetBytes("v2"));
        Assert.Equal("v2", Encoding.UTF8.GetString(await session.CatAsync("/hello.txt")));
        Assert.Empty(session.ConflictCopies);

        // changed remotely: fallback detects the different ETag and writes a conflict copy
        await RemoteReplaceAsync(node.CiphertextKey, "remote v3");
        var written = await session.PutFileAsync("", "hello.txt", Encoding.UTF8.GetBytes("local v3"));
        Assert.StartsWith("hello (Conflict from PC ", written.CleartextName);
        Assert.Equal("remote v3", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(PathOf(node.CiphertextKey))));
        Assert.Equal("local v3", Encoding.UTF8.GetString(await session.CatAsync("/" + written.CleartextName)));

        // new file with fallback: created
        var fresh = await session.PutFileAsync("", "fallback-new.txt", Encoding.UTF8.GetBytes("n"));
        Assert.Equal("fallback-new.txt", fresh.CleartextName);
        Assert.True(store.RejectedPuts > 0);
    }

    [Fact]
    public async Task Local_directory_store_detects_conflicts_too()
    {
        await using var session = VaultSession.UnlockLocal(_vault, Password);
        session.ConflictDeviceName = "PC";
        await session.CatAsync("/hello.txt");
        var node = await session.StatAsync("/hello.txt");
        var path = PathOf(node.CiphertextKey);
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("other writer"));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        var written = await session.PutFileAsync("", "hello.txt", Encoding.UTF8.GetBytes("mine"));
        Assert.StartsWith("hello (Conflict from PC ", written.CleartextName);
        Assert.Equal("other writer", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)));
    }

    [Theory]
    [InlineData("report.txt", "PC", 0, "report (Conflict from PC 2026-12-15 0830).txt")]
    [InlineData("archive.tar.gz", "a/b:c", 0, "archive.tar (Conflict from abc 2026-12-15 0830).gz")]
    [InlineData("README", "PC", 0, "README (Conflict from PC 2026-12-15 0830)")]
    [InlineData(".bashrc", "PC", 0, ".bashrc (Conflict from PC 2026-12-15 0830)")]
    [InlineData("report.txt", "PC", 1, "report (Conflict from PC 2026-12-15 0830 2).txt")]
    public void Conflict_copy_name_format(string name, string device, int attempt, string expected)
        => Assert.Equal(expected, VaultSession.ConflictCopyName(name, device, new DateTime(2026, 12, 15, 8, 30, 0), attempt));
}
