using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// The session cryptor is shared by parallel Backup Sync uploads and CfAPI callbacks.
/// AesSiv/AesCmac keep per-operation state, so concurrent use of one instance failed with
/// "Destination is too short" or produced wrong names. Each thread now has its own AesSiv.
/// </summary>
public class CryptorThreadSafetyTests
{
    private static readonly string[] Names =
    [
        "a.txt", "hello.txt", "café résumé.txt", "notes", "Photo 2026-12-15.jpg",
        new string('n', 180) + ".txt", "日本語のファイル名.md", "x",
    ];

    [Fact]
    public async Task Parallel_name_and_content_crypto_round_trips_and_names_are_deterministic()
    {
        using var mk = new Masterkey(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        using var cryptor = new Cryptor(mk);
        var dirIds = new[] { "", "3F2504E0-4F89-11D3-9A0C-0305E82C3301", "B1B2B3B4-0000-1111-2222-333344445555" };

        // Single-threaded reference values.
        var expectedNames = new Dictionary<(string, string), string>();
        var expectedDirs = new Dictionary<string, string>();
        foreach (var d in dirIds)
        {
            expectedDirs[d] = cryptor.EncryptDirId(Encoding.UTF8.GetBytes(d));
            foreach (var n in Names)
                expectedNames[(d, n)] = cryptor.EncryptFileName(n, Encoding.UTF8.GetBytes(d));
        }

        var errors = new ConcurrentBag<string>();
        const int threads = 16;
        const int iterations = 400;
        var tasks = Enumerable.Range(0, threads).Select(t => Task.Factory.StartNew(() =>
        {
            var rnd = new Random(1000 + t);
            for (var i = 0; i < iterations; i++)
            {
                var d = dirIds[rnd.Next(dirIds.Length)];
                var n = Names[rnd.Next(Names.Length)];
                var dirBytes = Encoding.UTF8.GetBytes(d);
                try
                {
                    var enc = cryptor.EncryptFileName(n, dirBytes);
                    if (enc != expectedNames[(d, n)])
                        errors.Add($"name ciphertext differs: {n} -> {enc}");
                    var dec = cryptor.DecryptFileName(enc, dirBytes);
                    if (dec != n)
                        errors.Add($"name round trip differs: {n} -> {dec}");
                    var dir = cryptor.EncryptDirId(dirBytes);
                    if (dir != expectedDirs[d])
                        errors.Add($"dir id hash differs: '{d}' -> {dir}");

                    var clear = Encoding.UTF8.GetBytes($"content {t}/{i} {n} " + new string('c', rnd.Next(0, 70000)));
                    var ct = cryptor.EncryptContent(clear);
                    var back = cryptor.DecryptContent(ct);
                    if (!clear.AsSpan().SequenceEqual(back))
                        errors.Add($"content round trip differs for {t}/{i}");
                }
                catch (Exception ex)
                {
                    errors.Add($"{ex.GetType().Name}: {ex.Message}");
                }
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        await Task.WhenAll(tasks);
        Assert.True(errors.IsEmpty, string.Join("\n", errors.Take(10)));
    }

    [Fact]
    public async Task Parallel_backup_sync_style_writes_and_listings_keep_every_name_and_content()
    {
        var vault = Path.Combine(Path.GetTempPath(), "cm-tls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(vault);
        try
        {
            const string password = "thread-safety-test-password";
            await using (var s = await VaultCreator.CreateAsync(new DirectoryObjectStore(vault), "", password, scryptCostParam: 2))
            {
                var notes = await s.CreateDirectoryAsync("", "notes");
                var files = Enumerable.Range(0, 60).Select(i => (
                    Dir: i % 2 == 0 ? "" : notes.DirId!,
                    Name: i % 5 == 0 ? $"file {i} " + new string('L', 190) + ".txt" : $"file {i} café.txt",
                    Body: $"body {i}\n" + new string((char)('a' + i % 26), i * 37))).ToList();

                await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (f, ct) =>
                {
                    await s.PutFileAsync(f.Dir, f.Name, Encoding.UTF8.GetBytes(f.Body), ct);
                });

                var errors = new ConcurrentBag<string>();
                await Parallel.ForEachAsync(Enumerable.Range(0, 8), async (_, ct) =>
                {
                    for (var round = 0; round < 5; round++)
                    {
                        var listing = await s.ListAsync("/", recursive: true, ct);
                        foreach (var f in files)
                        {
                            var path = (f.Dir == "" ? "/" : "/notes/") + f.Name;
                            if (!listing.Contains(path)) errors.Add("missing " + path);
                            var got = Encoding.UTF8.GetString(await s.CatAsync(path, ct));
                            if (got != f.Body) errors.Add("content differs " + path);
                        }
                        if (listing.Count != files.Count + 1) errors.Add("listing count " + listing.Count);
                    }
                });
                Assert.True(errors.IsEmpty, string.Join("\n", errors.Take(10)));

                // Overwriting in parallel must not add a second object for any name.
                await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (f, ct) =>
                {
                    await s.PutFileAsync(f.Dir, f.Name, Encoding.UTF8.GetBytes("changed " + f.Body), ct);
                });
                var after = await s.ListAsync("/", recursive: true);
                Assert.Equal(files.Count + 1, after.Count);
                foreach (var f in files)
                {
                    var path = (f.Dir == "" ? "/" : "/notes/") + f.Name;
                    Assert.Equal("changed " + f.Body, Encoding.UTF8.GetString(await s.CatAsync(path)));
                }
            }
        }
        finally
        {
            try { Directory.Delete(vault, true); } catch { }
        }
    }
}
