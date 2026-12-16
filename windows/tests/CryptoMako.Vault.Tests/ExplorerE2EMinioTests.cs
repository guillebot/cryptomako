#pragma warning disable CA1416 // Windows-only harness.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CryptoMako.CfApi;
using CryptoMako.S3;
using Xunit;
using Xunit.Abstractions;

namespace CryptoMako.Vault.Tests;

/// <summary>Skipped unless CRYPTOMAKO_E2E_EXPLORER=1 (and Windows 10 1803+).</summary>
public sealed class ExplorerE2EFactAttribute : FactAttribute
{
    public ExplorerE2EFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("CRYPTOMAKO_E2E_EXPLORER") != "1")
            Skip = "opt-in: set CRYPTOMAKO_E2E_EXPLORER=1 (and CRYPTOMAKO_E2E_MINIO_BIN or minio.exe on PATH)";
        else if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
            Skip = "needs Windows 10 1803+ (Cloud Files)";
    }
}

/// <summary>
/// Opt-in end-to-end Explorer harness: a throwaway MinIO on 127.0.0.1 (self-signed TLS, temp data
/// dir, dummy credentials), a fresh bucket and test vault, and a throwaway sync root in %TEMP%
/// registered as CryptoMako!SID!test-e2e-&lt;guid&gt;, driven through the real filesystem from other
/// processes. Never touches real buckets, the live CryptoMako!SID!default root or app data.
/// Always unregisters the sync root, stops MinIO and deletes the temp folder.
/// <code>
///   set CRYPTOMAKO_E2E_EXPLORER=1
///   set CRYPTOMAKO_E2E_MINIO_BIN=C:\path\to\minio.exe   (or minio.exe on PATH)
///   dotnet test --filter FullyQualifiedName~ExplorerE2EMinioTests
/// </code>
/// </summary>
public sealed class ExplorerE2EMinioTests
{
    private const string AccessKey = "cme2euser";
    private const string SecretKey = "cme2esecret-not-real-123";
    private const string Bucket = "cm-e2e";
    private const string VaultPrefix = "e2e-vault/";
    private const string VaultPassword = "e2e test password, not real";

    private readonly ITestOutputHelper _out;
    public ExplorerE2EMinioTests(ITestOutputHelper output) => _out = output;

    private void Step(string s) => _out.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s);

    private static string? FindMinio()
    {
        var env = Environment.GetEnvironmentVariable("CRYPTOMAKO_E2E_MINIO_BIN");
        if (!string.IsNullOrWhiteSpace(env)) return File.Exists(env) ? env : null;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "minio.exe");
                if (File.Exists(p)) return p;
            }
            catch { /* bad PATH entry */ }
        }
        return null;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static X509Certificate2 MakeCert(string certsDir)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        Directory.CreateDirectory(certsDir);
        File.WriteAllText(Path.Combine(certsDir, "public.crt"), cert.ExportCertificatePem());
        File.WriteAllText(Path.Combine(certsDir, "private.key"), key.ExportPkcs8PrivateKeyPem());
        return new X509Certificate2(cert.Export(X509ContentType.Cert));
    }

    private static HttpClient PinnedClient(X509Certificate2 cert) => new(new HttpClientHandler
    {
        // Trust exactly the throwaway certificate, nothing else.
        ServerCertificateCustomValidationCallback = (_, c, _, _) => c is not null && c.Thumbprint == cert.Thumbprint,
    })
    { Timeout = TimeSpan.FromSeconds(60) };

    private static S3ObjectStore Store(string endpoint, HttpClient http) =>
        new(S3Settings.From(endpoint, "us-east-1", Bucket, AccessKey, SecretKey), http, ownsHttpClient: false);

    private static async Task CreateBucketAsync(HttpClient http, string endpoint)
    {
        var uri = new Uri(endpoint.TrimEnd('/') + "/" + Bucket);
        var headers = SigV4.Sign(HttpMethod.Put, uri, new SigV4.Credentials { AccessKey = AccessKey, SecretKey = SecretKey, Region = "us-east-1" });
        using var req = new HttpRequestMessage(HttpMethod.Put, uri);
        foreach (var (k, v) in headers)
            if (!k.Equals("host", StringComparison.OrdinalIgnoreCase))
                req.Headers.TryAddWithoutValidation(k, v);
        using var resp = await http.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode, "create bucket: " + (int)resp.StatusCode + " " + await resp.Content.ReadAsStringAsync());
    }

    private static async Task<HashSet<string>> Tree(VaultSession s) =>
        (await s.ListAsync("/", recursive: true)).ToHashSet(StringComparer.Ordinal);

    private static Task<bool> Until(Func<Task<bool>> cond, int ms = 30000) => TestSyncRoot.WaitUntilAsync(cond, ms);

    private static void Ps(string script)
    {
        var o = TestSyncRoot.Ps(script);
        Assert.DoesNotContain("PSERR", o);
    }

    [ExplorerE2EFact]
    public async Task Explorer_end_to_end_against_local_minio()
    {
        var minio = FindMinio();
        Assert.True(minio is not null, "MinIO not found: set CRYPTOMAKO_E2E_MINIO_BIN or put minio.exe on PATH");

        var tag = Guid.NewGuid().ToString("N")[..12];
        var baseDir = Path.Combine(Path.GetTempPath(), "cm-e2e-explorer-" + tag);
        var root = Path.Combine(baseDir, "SyncRoot");
        var account = "test-e2e-" + tag;
        var syncRootId = TestSyncRoot.ShellSyncRootIdFor(account);
        Process? server = null;
        HttpClient? http = null;
        CloudFilesProvider? provider = null;
        VaultSession? session = null;
        try
        {
            // ---- MinIO --------------------------------------------------------------------
            var cert = MakeCert(Path.Combine(baseDir, "certs"));
            Directory.CreateDirectory(Path.Combine(baseDir, "data"));
            var port = FreePort();
            var endpoint = "https://127.0.0.1:" + port;
            var psi = new ProcessStartInfo(minio!,
                $"server \"{Path.Combine(baseDir, "data")}\" --address 127.0.0.1:{port} --console-address 127.0.0.1:{FreePort()} --certs-dir \"{Path.Combine(baseDir, "certs")}\" --quiet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["MINIO_ROOT_USER"] = AccessKey;
            psi.Environment["MINIO_ROOT_PASSWORD"] = SecretKey;
            psi.Environment["MINIO_BROWSER"] = "off";
            psi.Environment["MINIO_UPDATE"] = "off";
            server = Process.Start(psi)!;
            server.OutputDataReceived += (_, _) => { };
            server.ErrorDataReceived += (_, _) => { };
            server.BeginOutputReadLine();
            server.BeginErrorReadLine();
            http = PinnedClient(cert);
            var h = http;
            Assert.True(await Until(async () => (await h.GetAsync(endpoint + "/minio/health/live")).IsSuccessStatusCode, 60000), "MinIO did not start");
            await CreateBucketAsync(http, endpoint);
            Step("MinIO up on " + endpoint);

            // ---- vault ----------------------------------------------------------------------
            session = await VaultCreator.CreateAsync(Store(endpoint, http), VaultPrefix, VaultPassword, Bucket);
            var photo = RandomNumberGenerator.GetBytes(300 * 1024 + 17);
            await session.PutAtCleartextPathAsync("/docs/a.txt", Encoding.UTF8.GetBytes("alpha"));
            await session.PutAtCleartextPathAsync("/docs/deep/b.txt", Encoding.UTF8.GetBytes("bravo"));
            await session.PutAtCleartextPathAsync("/photo.bin", photo);
            await session.PutAtCleartextPathAsync("/rename me.txt", Encoding.UTF8.GetBytes("charlie"));
            await session.PutAtCleartextPathAsync("/delete me.txt", Encoding.UTF8.GetBytes("delta"));
            await session.PutAtCleartextPathAsync("/old folder/inner.txt", Encoding.UTF8.GetBytes("echo"));
            Step("vault created");

            async Task<VaultSession> Remote() => await VaultSession.UnlockAsync(Store(endpoint, h), VaultPrefix, VaultPassword);

            // ---- sync root ------------------------------------------------------------------
            Directory.CreateDirectory(root);
            provider = new CloudFilesProvider(root) { DisplayName = "CryptoMako - E2E" };
            provider.AttachSession(session);
            provider.RegisterSyncRoot(account);
            provider.Connect();
            await provider.PopulateRootPlaceholdersAsync();
            Assert.Equal(syncRootId, provider.GetStatus().ShellSyncRootId);
            Assert.Equal("CryptoMako - E2E", TestSyncRoot.RegistryDisplayName(syncRootId));
            var p = provider;
            Task<bool> Settled() => Until(() => Task.FromResult(p.PendingUploads == 0 && p.PendingLocalItems.Count == 0));
            async Task<bool> InVault(string path, bool present = true)
            {
                return await Until(async () => { await using var r = await Remote(); return (await Tree(r)).Contains(path) == present; });
            }
            Step("sync root registered " + syncRootId);

            // 1. nested listing
            Assert.Contains("docs", TestSyncRoot.CrossProcessList(root));
            Assert.Contains("deep", TestSyncRoot.CrossProcessList(Path.Combine(root, "docs")));
            Assert.Contains("b.txt", TestSyncRoot.CrossProcessList(Path.Combine(root, "docs", "deep")));
            Step("nested listing ok");

            // 2. hydration
            Assert.EndsWith("alpha", TestSyncRoot.CrossProcessRead(Path.Combine(root, "docs", "a.txt")));
            Assert.EndsWith("bravo", TestSyncRoot.CrossProcessRead(Path.Combine(root, "docs", "deep", "b.txt")));
            Assert.Contains("READ OK", TestSyncRoot.CrossProcessRead(Path.Combine(root, "photo.bin")));
            Assert.Equal(photo, File.ReadAllBytes(Path.Combine(root, "photo.bin")));
            Step("hydration ok");

            // 3. create
            Ps($"Set-Content -LiteralPath {TestSyncRoot.Q(Path.Combine(root, "new.txt"))} -Value 'new' -NoNewline; " +
               $"New-Item -ItemType Directory {TestSyncRoot.Q(Path.Combine(root, "new folder"))} | Out-Null; " +
               $"Set-Content -LiteralPath {TestSyncRoot.Q(Path.Combine(root, "new folder", "n.txt"))} -Value 'n' -NoNewline");
            Assert.True(await InVault("/new.txt"));
            Assert.True(await InVault("/new folder/n.txt"));
            Assert.True(await Settled());
            Step("create ok");

            // 4. rename / move
            Ps($"Rename-Item -LiteralPath {TestSyncRoot.Q(Path.Combine(root, "rename me.txt"))} -NewName 'renamed.txt'; " +
               $"Move-Item -LiteralPath {TestSyncRoot.Q(Path.Combine(root, "renamed.txt"))} -Destination {TestSyncRoot.Q(Path.Combine(root, "docs", "renamed.txt"))}; " +
               $"Rename-Item -LiteralPath {TestSyncRoot.Q(Path.Combine(root, "old folder"))} -NewName 'new name folder'");
            await using (var r = await Remote())
            {
                var t = await Tree(r);
                Assert.Contains("/docs/renamed.txt", t);
                Assert.DoesNotContain("/rename me.txt", t);
                Assert.Contains("/new name folder/inner.txt", t);
                Assert.DoesNotContain("/old folder/", t);
            }
            Assert.EndsWith("charlie", TestSyncRoot.CrossProcessRead(Path.Combine(root, "docs", "renamed.txt")));
            Assert.EndsWith("echo", TestSyncRoot.CrossProcessRead(Path.Combine(root, "new name folder", "inner.txt")));
            Step("rename/move ok");

            // 5. delete
            Ps($"Remove-Item -LiteralPath {TestSyncRoot.Q(Path.Combine(root, "delete me.txt"))}; Remove-Item -LiteralPath {TestSyncRoot.Q(Path.Combine(root, "new folder"))} -Recurse -Force");
            Assert.True(await InVault("/delete me.txt", present: false));
            Assert.True(await InVault("/new folder/", present: false));
            Step("delete ok");

            // 6. remote change picked up
            await using (var r = await Remote())
                await r.PutAtCleartextPathAsync("/docs/remote.txt", Encoding.UTF8.GetBytes("from another device"));
            await provider.RefreshDirectoryAsync("/docs");
            Assert.Contains("remote.txt", TestSyncRoot.CrossProcessList(Path.Combine(root, "docs")));
            Assert.EndsWith("from another device", TestSyncRoot.CrossProcessRead(Path.Combine(root, "docs", "remote.txt")));
            Step("remote change ok");

            // 7. lock / unlock, with the already-exists-remotely link case
            TestSyncRoot.CrossProcessList(root);
            provider.Disconnect();
            provider.ClearCaches(session);
            await session.DisposeAsync();
            session = null;
            File.WriteAllText(Path.Combine(root, "while locked.txt"), "offline");
            Directory.CreateDirectory(Path.Combine(root, "shared"));
            File.WriteAllText(Path.Combine(root, "shared", "local.txt"), "pc");
            await using (var r = await Remote())
                await r.PutAtCleartextPathAsync("/shared/server.txt", Encoding.UTF8.GetBytes("server"));
            session = await Remote();
            provider.AttachSession(session);
            provider.Connect();
            Assert.True(await InVault("/while locked.txt"));
            Assert.True(await InVault("/shared/local.txt"));
            Assert.True(await Settled());
            Assert.Empty(provider.DirtyFiles);
            await using (var r = await Remote())
            {
                Assert.Single(await r.ListNodesAsync("/"), n => n.CleartextName == "shared");
                Assert.DoesNotContain(await Tree(r), x => VaultSession.IsConflictCopyName(x.TrimEnd('/').Split('/')[^1]));
            }
            var sharedList = TestSyncRoot.CrossProcessList(Path.Combine(root, "shared"));
            Assert.Contains("server.txt", sharedList);
            Assert.Contains("local.txt", sharedList);
            Step("lock/unlock + link ok");

            // 8. display name change keeps the id
            provider.Disconnect();
            provider.DisplayName = "CryptoMako - E2E renamed";
            provider.RegisterSyncRoot(account);
            provider.Connect();
            Assert.Equal(syncRootId, provider.GetStatus().ShellSyncRootId);
            Assert.Equal("CryptoMako - E2E renamed", TestSyncRoot.RegistryDisplayName(syncRootId));
            Assert.Contains("docs", TestSyncRoot.CrossProcessList(root));
            Step("display name change ok");
        }
        finally
        {
            try { provider?.Disconnect(); } catch { }
            try { provider?.UnregisterSyncRoot(account); } catch { }
            try { provider?.Dispose(); } catch { }
            try { if (session is not null) await session.DisposeAsync(); } catch { }
            try { http?.Dispose(); } catch { }
            try { if (server is not null && !server.HasExited) { server.Kill(entireProcessTree: true); server.WaitForExit(10000); } } catch { }
            try { server?.Dispose(); } catch { }
            TestSyncRoot.TryDeleteTree(baseDir);
        }
        Assert.False(TestSyncRoot.RegistryKeyExists(syncRootId), "E2E sync-root registration left behind");
        Assert.False(Directory.Exists(baseDir), "E2E temp folder left behind");
    }
}
