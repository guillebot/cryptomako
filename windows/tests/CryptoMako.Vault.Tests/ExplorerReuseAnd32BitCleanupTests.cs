using CryptoMako.CfApi;
using Microsoft.Win32;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Explorer reuse + stale 32-bit "(32-bit)" namespace cleanup.
/// Registry tests never touch the live CryptoMako registration: they only create and remove their own
/// random CLSIDs, and they never call orphan cleanup (which scrubs every CryptoMako registration).
/// </summary>
public class ExplorerReuseAnd32BitCleanupTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    [Fact]
    public void Unknown_account_is_not_reported_as_registered()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "cm-reuse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var provider = new CloudFilesProvider(dir);
            Assert.False(provider.TryAdoptExistingRegistration("cm-test-" + Guid.NewGuid().ToString("N")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Missing_folder_is_never_adopted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "cm-reuse-missing-" + Guid.NewGuid().ToString("N"));
        var provider = new CloudFilesProvider(dir);
        Assert.False(provider.TryAdoptExistingRegistration("default"));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Stale_32bit_only_CryptoMako_namespace_clsid_is_removed_and_64bit_one_is_kept()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem) return;
        var stale = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        var keep64 = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        var foreign = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        using var cu32 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
        using var cu64 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        try
        {
            CreateFolderClsid(cu32, stale, "CryptoMako", Path.Combine(Path.GetTempPath(), "CryptoMako", "SyncRoot-test"));
            // Same CLSID present in the 64-bit view: not a 32-bit-only leftover.
            CreateFolderClsid(cu32, keep64, "CryptoMako", Path.Combine(Path.GetTempPath(), "CryptoMako", "SyncRoot-test"));
            CreateFolderClsid(cu64, keep64, "CryptoMako", Path.Combine(Path.GetTempPath(), "CryptoMako", "SyncRoot-test"));
            // Not CryptoMako: never touched.
            CreateFolderClsid(cu32, foreign, "Someone Else", Path.Combine(Path.GetTempPath(), "CryptoMako", "SyncRoot-test"));

            new CloudFilesProvider(Path.GetTempPath()).RemoveStale32BitNamespaceEntries();

            using (var w = cu32.OpenSubKey(@"Software\Classes\CLSID"))
            {
                Assert.DoesNotContain(stale, w!.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);
                Assert.Contains(keep64, w.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);
                Assert.Contains(foreign, w.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);
            }
            using (var s = cu64.OpenSubKey(@"Software\Classes\CLSID"))
            {
                Assert.Contains(keep64, s!.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);
            }
        }
        finally
        {
            foreach (var g in new[] { stale, keep64, foreign })
            {
                try { cu32.DeleteSubKeyTree(@"Software\Classes\CLSID\" + g, throwOnMissingSubKey: false); } catch { /* ignore */ }
                try { cu64.DeleteSubKeyTree(@"Software\Classes\CLSID\" + g, throwOnMissingSubKey: false); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public void Connect_tries_reuse_before_orphan_scrub_and_hard_recreate()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot, "windows", "src", "CryptoMako.Desktop", "ExplorerViewerController.cs"));
        var start = src.IndexOf("private async Task ConnectCoreAsync", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = src.Substring(start, src.IndexOf("private bool TryReuseExistingSyncRoot", start, StringComparison.Ordinal) - start);
        var reuse = body.IndexOf("TryReuseExistingSyncRoot()", StringComparison.Ordinal);
        var scrub = body.IndexOf("_provider.CleanupOrphans(_account)", StringComparison.Ordinal);
        var recreate = body.IndexOf("HardRecreateSyncRootDirectory();", StringComparison.Ordinal);
        Assert.True(reuse > 0, "connect must try to reuse the existing sync root");
        Assert.True(reuse < scrub && reuse < recreate, "reuse must run before the orphan scrub / hard recreate");
    }

    [Fact]
    public void Desktop_project_is_native_64bit()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot, "windows", "src", "CryptoMako.Desktop", "CryptoMako.Desktop.csproj"));
        Assert.Contains("<Prefer32Bit>false</Prefer32Bit>", csproj);
        Assert.Contains("win-x64", csproj);
        Assert.DoesNotContain("win-x86", csproj);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CreateFolderClsid(RegistryKey root, string guid, string name, string target)
    {
        using var k = root.CreateSubKey(@"Software\Classes\CLSID\" + guid);
        k.SetValue(null, name);
        using var init = k.CreateSubKey(@"Instance\InitPropertyBag");
        init.SetValue("TargetFolderPath", target);
    }
}
