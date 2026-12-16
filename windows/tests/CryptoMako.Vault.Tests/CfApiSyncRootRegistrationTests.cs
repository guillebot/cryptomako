#pragma warning disable CA1416 // Windows-only; every test returns early on other OSes.
using CryptoMako.App;
using CryptoMako.CfApi;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Sync-root registration, Explorer display names and id stability, on throwaway roots only
/// (unique %TEMP% folder + "test-&lt;guid&gt;" account). Never touches CryptoMako!SID!default.
/// </summary>
public sealed class CfApiSyncRootRegistrationTests
{
    private readonly ITestOutputHelper _out;
    public CfApiSyncRootRegistrationTests(ITestOutputHelper output) => _out = output;

    private static HashSet<string> NonTestRegistrations()
    {
        using var key = Registry.CurrentUser.OpenSubKey(TestSyncRoot.SyncRootManagerKey.TrimEnd('\\'));
        return (key?.GetSubKeyNames() ?? Array.Empty<string>())
            .Where(n => !n.Contains("!test-", StringComparison.OrdinalIgnoreCase)
                        && !n.Contains("!subdir-", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Register_uses_unique_test_id_and_display_name_then_cleans_up()
    {
        if (!TestSyncRoot.Supported) return;
        var before = NonTestRegistrations();
        string id, baseDir;
        await using (var t = await TestSyncRoot.StartAsync("CryptoMako - Reg Test"))
        {
            id = t.Provider.GetStatus().ShellSyncRootId ?? "";
            baseDir = t.BaseDir;
            _out.WriteLine(id);
            Assert.Equal(t.SyncRootId, id);
            Assert.StartsWith(CloudFilesProvider.SyncRootIdPrefix, id, StringComparison.Ordinal);
            Assert.EndsWith("!" + t.Account, id, StringComparison.Ordinal);
            Assert.DoesNotContain("!default", id, StringComparison.Ordinal);
            Assert.True(t.Provider.IsConnected);
            Assert.Equal("CryptoMako - Reg Test", TestSyncRoot.RegistryDisplayName(id));
            Assert.Equal(true, CloudFilesProvider.IsPlaceholder(t.Fs("hello.txt")));
            Assert.Contains("LIST OK", TestSyncRoot.CrossProcessList(t.Root));
        }
        Assert.False(TestSyncRoot.RegistryKeyExists(id), "test sync-root registration left behind");
        Assert.False(Directory.Exists(baseDir), "temp sync root left behind");
        // Other registrations (the live vault, other apps) are untouched.
        Assert.True(before.SetEquals(NonTestRegistrations()), "a non-test sync root registration changed");
    }

    [Fact]
    public async Task Display_name_change_reregisters_with_same_id()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync("CryptoMako - Before");
        var id = t.Provider.GetStatus().ShellSyncRootId;
        Assert.Equal("CryptoMako - Before", TestSyncRoot.RegistryDisplayName(t.SyncRootId));

        // Vault rename: the app builds a new provider with the new name on the same path + account.
        t.Provider.Disconnect();
        t.Provider.DisplayName = "CryptoMako - After";
        t.Provider.RegisterSyncRoot(t.Account);
        t.Provider.Connect();

        Assert.Equal(id, t.Provider.GetStatus().ShellSyncRootId);
        Assert.Equal("CryptoMako - After", TestSyncRoot.RegistryDisplayName(t.SyncRootId));
        var list = TestSyncRoot.CrossProcessList(t.Root);
        Assert.Contains("LIST OK", list);
        Assert.Contains("hello.txt", list);
    }

    [Fact]
    public async Task Two_vaults_have_separate_roots_and_unregistering_one_keeps_the_other()
    {
        if (!TestSyncRoot.Supported) return;
        await using var a = await TestSyncRoot.StartAsync("CryptoMako - A");
        string bId;
        await using (var b = await TestSyncRoot.StartAsync("CryptoMako - B"))
        {
            bId = b.SyncRootId;
            Assert.NotEqual(a.SyncRootId, b.SyncRootId);
            Assert.Equal("CryptoMako - A", TestSyncRoot.RegistryDisplayName(a.SyncRootId));
            Assert.Equal("CryptoMako - B", TestSyncRoot.RegistryDisplayName(b.SyncRootId));
            Assert.Contains("hello.txt", TestSyncRoot.CrossProcessList(b.Root));
        }
        Assert.False(TestSyncRoot.RegistryKeyExists(bId));
        Assert.True(TestSyncRoot.RegistryKeyExists(a.SyncRootId));
        Assert.True(a.Provider.IsConnected);
        var list = TestSyncRoot.CrossProcessList(a.Root);
        Assert.Contains("LIST OK", list);
        Assert.Contains("notes", list);
    }

    // ---- naming / id rules (no registration) --------------------------------------------------

    private sealed class NoSecrets : ISecretStore
    {
        public bool IsPersistent => false;
        public string? GetSecret(string account) => null;
        public void SetSecret(string account, string value) { }
        public void DeleteSecret(string account) { }
    }

    private static VaultController Controller(VaultProfile? p) =>
        new(p, p?.Settings ?? new VaultSettings(), new NoSecrets(), () => new AppPreferences(), _ => { });

    [Fact]
    public void Vault_one_keeps_default_account_and_plain_name()
    {
        var legacy = new VaultProfile { Name = "Photos", UsesLegacyStorage = true };
        Assert.Equal("default", legacy.SyncRootAccount);
        Assert.Equal("CryptoMako", Controller(legacy).ExplorerDisplayName);
        Assert.Equal("default", Controller(null).SyncRootAccount);
        Assert.Equal("CryptoMako", Controller(null).ExplorerDisplayName);
    }

    [Fact]
    public void Rename_changes_display_name_but_not_account_or_id()
    {
        var store = new VaultProfilesStore();
        var p = store.Add("Work", new VaultSettings { Bucket = "b", Endpoint = "https://s3.example.invalid" });
        var account = p.SyncRootAccount;
        var id = p.Id;
        Assert.Equal(p.Id, account);
        Assert.NotEqual("default", account);
        Assert.Equal("CryptoMako - Work", Controller(p).ExplorerDisplayName);

        store.Rename("Work", "Work Archive");
        Assert.Equal(id, p.Id);
        Assert.Equal(account, p.SyncRootAccount);
        Assert.Equal("CryptoMako - Work Archive", Controller(p).ExplorerDisplayName);
        Assert.Equal(TestSyncRoot.ShellSyncRootIdFor(account), TestSyncRoot.ShellSyncRootIdFor(p.SyncRootAccount));
    }

    [Fact]
    public void Sync_root_folders_are_per_vault_and_stable_across_rename()
    {
        var store = new VaultProfilesStore();
        var a = store.Add("Alpha", new VaultSettings { Bucket = "a", Endpoint = "https://s3.example.invalid" });
        var b = store.Add("Beta", new VaultSettings { Bucket = "b", Endpoint = "https://s3.example.invalid" });
        var pathA = AppPaths.SyncRootPathFor(a);
        Assert.NotEqual(pathA, AppPaths.SyncRootPathFor(b));
        store.Rename("Alpha", "Alpha 2");
        Assert.Equal(pathA, AppPaths.SyncRootPathFor(a));
        // Tests resolve app paths under %TEMP%, never the real %LOCALAPPDATA%\CryptoMako.
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(pathA), StringComparison.OrdinalIgnoreCase);
    }
}
