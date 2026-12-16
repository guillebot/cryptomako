using CryptoMako.App;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// macOS parity: the vault password is kept per vault (macOS Keychain "vault-password.&lt;id&gt;",
/// Windows Credential Manager "CryptoMako/CRYPTOMAKO_PASSWORD.&lt;id&gt;") after a successful unlock,
/// used by automatic unlock at launch, and deleted on Remove vault. Dummy passwords only;
/// runs under the assembly's test isolation (temp app-data).
/// </summary>
[Collection("appdata")]
public sealed class VaultPasswordPersistenceTests : IDisposable
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
    private static string FixtureVault => Path.Combine(RepoRoot, "fixtures", "vault");
    private static string FixturePassword =>
        File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "PASSWORD")).TrimEnd('\n', '\r');

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cm-pw-" + Guid.NewGuid().ToString("N"));

    public VaultPasswordPersistenceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class MemoryStore : ISecretStore
    {
        public readonly Dictionary<string, string> Map = new(StringComparer.Ordinal);
        public bool IsPersistent => true;
        public string? GetSecret(string account) => Map.TryGetValue(account, out var v) ? v : null;
        public void SetSecret(string account, string value) => Map[account] = value;
        public void DeleteSecret(string account) => Map.Remove(account);
    }

    private void ResetConfig()
    {
        foreach (var f in new[] { AppPaths.VaultsPath, AppPaths.SettingsPath, AppPaths.PreferencesPath })
            if (File.Exists(f)) File.Delete(f);
    }

    /// <summary>Copies the fixture vault and registers it as a local vault with autoReconnect as given.</summary>
    private async Task<(MainViewModel Vm, MemoryStore Secrets, VaultProfile Profile)> NewLocalVaultAsync(bool autoReconnect)
    {
        ResetConfig();
        var vaultDir = Path.Combine(_dir, "vault-" + Guid.NewGuid().ToString("N"));
        CopyDir(FixtureVault, vaultDir);
        var secrets = new MemoryStore();
        var vm = new MainViewModel(secrets);
        var settings = new VaultSettings { StorageMode = "local", LocalVaultPath = vaultDir, AutoReconnect = autoReconnect };
        var p = vm.AddVault("pw-test", settings);
        await vm.SelectVaultAsync(p.Id);
        return (vm, secrets, p);
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(d.Replace(from, to));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, f.Replace(from, to), overwrite: true);
    }

    [Fact]
    public void Password_account_is_per_vault_like_mac_keychain()
    {
        var p = new VaultProfile { Id = "ABC-123", Name = "x" };
        Assert.Equal("CRYPTOMAKO_PASSWORD.ABC-123", VaultSecrets.Account(SecretAccounts.Password, p));
        Assert.Equal("CryptoMako/CRYPTOMAKO_PASSWORD.ABC-123", SecretAccounts.ServiceName + "/" + VaultSecrets.Account(SecretAccounts.Password, p));
    }

    [Fact]
    public async Task Successful_unlock_with_typed_password_saves_it_for_that_vault()
    {
        var (vm, secrets, p) = await NewLocalVaultAsync(autoReconnect: true);
        await using (vm)
        {
            vm.Password = FixturePassword;
            await vm.UnlockAsync();
            Assert.True(vm.Selected.IsUnlocked);
            Assert.Equal("", vm.Password);
        }
        Assert.Equal(FixturePassword, secrets.Map[$"{SecretAccounts.Password}.{p.Id}"]);
    }

    [Fact]
    public async Task Failed_unlock_does_not_save_the_wrong_password()
    {
        var (vm, secrets, p) = await NewLocalVaultAsync(autoReconnect: true);
        await using (vm)
        {
            vm.Password = "definitely-wrong-password";
            await Assert.ThrowsAnyAsync<Exception>(() => vm.UnlockAsync());
        }
        Assert.False(secrets.Map.ContainsKey($"{SecretAccounts.Password}.{p.Id}"));
        Assert.DoesNotContain(secrets.Map.Values, v => v == "definitely-wrong-password");
    }

    [Fact]
    public async Task Saved_password_unlocks_automatically_on_next_launch_when_auto_reconnect_is_on()
    {
        var (vm, secrets, p) = await NewLocalVaultAsync(autoReconnect: true);
        await using (vm)
        {
            vm.Password = FixturePassword;
            await vm.UnlockAsync();
        }
        await using (var again = new MainViewModel(secrets))
        {
            Assert.False(again.Selected.IsUnlocked);
            await again.InitializeConnectivityAsync();
            Assert.True(again.Selected.IsUnlocked, "auto-unlock at launch should use the saved password");
        }
        ResetConfig();
    }

    [Fact]
    public async Task Save_settings_with_typed_password_saves_it()
    {
        var (vm, secrets, p) = await NewLocalVaultAsync(autoReconnect: false);
        await using (vm)
        {
            vm.Password = FixturePassword;
            vm.SaveSettings();
        }
        Assert.Equal(FixturePassword, secrets.Map[$"{SecretAccounts.Password}.{p.Id}"]);
        ResetConfig();
    }

    [Fact]
    public async Task Remove_vault_deletes_its_saved_password()
    {
        var (vm, secrets, p) = await NewLocalVaultAsync(autoReconnect: true);
        await using (vm)
        {
            vm.Password = FixturePassword;
            await vm.UnlockAsync();
            Assert.True(secrets.Map.ContainsKey($"{SecretAccounts.Password}.{p.Id}"));
            await vm.RemoveVaultAsync(p.Id);
        }
        Assert.False(secrets.Map.ContainsKey($"{SecretAccounts.Password}.{p.Id}"));
        ResetConfig();
    }

    [Fact]
    public async Task Saved_password_is_reported_as_saved_and_empty_unlock_uses_it_after_restart()
    {
        var (vm, secrets, p) = await NewLocalVaultAsync(autoReconnect: false);
        await using (vm)
        {
            Assert.False(vm.HasSavedPassword(vm.Selected));
            vm.Password = FixturePassword;
            await vm.UnlockAsync();
            Assert.True(vm.HasSavedPassword(vm.Selected));
        }
        // "Restart" with auto-connect off: the vault stays locked, but Unlock with an empty box uses the saved password.
        await using (var again = new MainViewModel(secrets))
        {
            Assert.True(again.HasSavedPassword(again.Selected));
            again.Password = "";
            await again.UnlockAsync();
            Assert.True(again.Selected.IsUnlocked);
        }
        Assert.Equal("Leave empty to keep the saved one", MainViewModel.SavedPasswordPlaceholder);
        ResetConfig();
    }
}
