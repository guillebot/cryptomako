using System.Diagnostics;
using System.Text;
using CryptoMako.CfApi;
using Xunit;
using Xunit.Abstractions;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Regression for "Explorer shows CryptoMako but subfolders cannot be opened":
/// listing a child directory placeholder from another process failed with Win32 1921
/// (ERROR_CANT_RESOLVE_FILENAME) after ~513 FETCH_PLACEHOLDERS callbacks, each leaking
/// provider process handles, because the FETCH_PLACEHOLDERS ACK did not disable
/// on-demand population.
/// Uses a temp directory and a unique test account (CryptoMako!SID!subdir-&lt;guid&gt;);
/// never touches the live CryptoMako!SID!default root and never calls CleanupOrphans.
/// </summary>
public sealed class CfApiSubdirectoryListingTests
{
    private readonly ITestOutputHelper _out;
    public CfApiSubdirectoryListingTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    private static string FixtureVault => Path.Combine(RepoRoot, "fixtures", "vault");

    private static string Password =>
        File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "PASSWORD")).TrimEnd('\n', '\r');

    private static int HandleCount()
    {
        using var me = Process.GetCurrentProcess();
        me.Refresh();
        return me.HandleCount;
    }

    /// <summary>Runs GetAttributes + directory listing in a separate process (like Explorer).</summary>
    private static (string Output, int ExitCode) CrossProcessList(string path)
    {
        var script =
            "$p=$env:CM_TEST_PROBE; " +
            "try { $a=[IO.File]::GetAttributes($p); Write-Output ('ATTR 0x{0:X}' -f [int]$a) } catch { Write-Output ('ATTR ERR 0x{0:X8}' -f $_.Exception.HResult) }; " +
            "try { $e=[IO.Directory]::GetFileSystemEntries($p); Write-Output ('LIST OK [' + (($e | ForEach-Object { [IO.Path]::GetFileName($_) }) -join '|') + ']') } " +
            "catch { Write-Output ('LIST ERR 0x{0:X8} ' -f $_.Exception.HResult + $_.Exception.Message) }";
        var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + enc)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["CM_TEST_PROBE"] = path;
        using var pr = Process.Start(psi)!;
        var o = pr.StandardOutput.ReadToEnd();
        pr.WaitForExit(60000);
        return (o.Replace("\r", "").Trim().Replace("\n", " | "), pr.ExitCode);
    }

    [Fact]
    public async Task SubdirectoryListing_CrossProcess_Succeeds_Without1921_OrHandleLeak()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
            return;
        Assert.True(Directory.Exists(FixtureVault), "fixture vault missing: " + FixtureVault);

        var guid = Guid.NewGuid().ToString("N")[..12];
        var acct = "subdir-" + guid;
        var baseDir = Path.Combine(Path.GetTempPath(), "cm-subdir-test-" + guid);
        var root = Path.Combine(baseDir, "SyncRoot");
        Directory.CreateDirectory(root);

        var session = VaultSession.UnlockLocal(FixtureVault, Password);
        var provider = new CloudFilesProvider(root);
        try
        {
            provider.AttachSession(session);
            provider.RegisterSyncRoot(acct);
            var id = provider.GetStatus().ShellSyncRootId ?? "";
            Assert.EndsWith("!" + acct, id, StringComparison.Ordinal);
            Assert.DoesNotContain("!default", id, StringComparison.Ordinal);
            provider.Connect();
            Assert.True(provider.IsConnected);
            await provider.PopulateRootPlaceholdersAsync(recursive: false);

            var rootList = CrossProcessList(root);
            _out.WriteLine("root: " + rootList.Output);
            Assert.Contains("LIST OK", rootList.Output);
            Assert.Contains("notes", rootList.Output);

            // Warm up once so first-use allocations do not count as a leak.
            var warm = CrossProcessList(Path.Combine(root, "bin"));
            _out.WriteLine("bin warm: " + warm.Output);

            var before = HandleCount();
            var iterations = 0;
            foreach (var (child, expected) in new[] { ("bin", "tiny.png"), ("notes", "todo.md") })
            {
                var cp = Path.Combine(root, child);
                for (var i = 0; i < 3; i++)
                {
                    var r = CrossProcessList(cp);
                    iterations++;
                    _out.WriteLine($"{child} #{i}: {r.Output}");
                    Assert.DoesNotContain("0x80131501", r.Output); // .NET wrapper of Win32 1921
                    Assert.DoesNotContain("cannot be resolved", r.Output, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("LIST OK", r.Output);
                    Assert.Contains(expected, r.Output);
                }

                var inProc = Directory.GetFileSystemEntries(cp).Select(Path.GetFileName).ToList();
                Assert.Contains(expected, inProc);
            }
            Thread.Sleep(300);
            var after = HandleCount();
            _out.WriteLine($"provider handles {before} -> {after} over {iterations} child listings");
            // Before the fix each child listing leaked ~3000 handles; allow a small margin.
            Assert.True(after - before < 100,
                $"provider handle leak: {before} -> {after} over {iterations} subdirectory listings");

            // Hydration still works for a file inside a populated subdirectory.
            var hydrated = await File.ReadAllTextAsync(Path.Combine(root, "notes", "todo.md"));
            Assert.False(string.IsNullOrEmpty(hydrated));
        }
        finally
        {
            try { provider.Disconnect(); } catch { }
            try { provider.UnregisterSyncRoot(acct); } catch { }
            try { provider.Dispose(); } catch { }
            try { session.Dispose(); } catch { }
            try { if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true); } catch { }
        }

        Assert.False(Directory.Exists(baseDir), "temp test dir left behind");
    }
}
