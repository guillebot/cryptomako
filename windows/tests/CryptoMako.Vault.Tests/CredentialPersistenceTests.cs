using CryptoMako.App;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Vault #1 (usesLegacyStorage) settings and secrets survive restarts and reinstalls:
/// settings (incl. the access key ID) are kept in vaults.json, secrets in per-vault
/// Credential Manager entries. Runs under the assembly's test isolation (temp app-data).
/// All keys/secrets here are dummy values.
/// </summary>
[Collection("appdata")]
public sealed class CredentialPersistenceTests : IDisposable
{
    private const string DummyAccessKey = "example-access-id-0001";
    private const string DummySecret = "dummy-secret-not-real";
    private const string VaultId = "13D1EA01-8F2B-4D46-99A9-A6A650BCA6C0";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cm-persist-" + Guid.NewGuid().ToString("N"));

    public CredentialPersistenceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private string P(string name) => Path.Combine(_dir, name);

    private sealed class MemoryStore : ISecretStore
    {
        public readonly Dictionary<string, string> Map = new(StringComparer.Ordinal);
        public bool FailWrites;
        public bool IsPersistent => true;
        public string? GetSecret(string account) => Map.TryGetValue(account, out var v) ? v : null;
        public void SetSecret(string account, string value)
        {
            if (FailWrites) throw new InvalidOperationException("CredWrite failed: test");
            Map[account] = value;
        }
        public void DeleteSecret(string account) => Map.Remove(account);
    }

    /// <summary>monster's layout: vaults.json vault #1 with accessKey "", settings.json with the key.</summary>
    private void WriteMonsterLayout(bool legacy = true)
    {
        File.WriteAllText(P("vaults.json"), $$"""
        {
          "version": 1,
          "profiles": [
            {
              "id": "{{VaultId}}",
              "name": "truenas-vault",
              "settings": {
                "storageMode": "s3",
                "endpoint": "https://s3.example:9000",
                "region": "us-east-1",
                "bucket": "vault",
                "prefix": "",
                "accessKey": "",
                "localVaultPath": "",
                "autoReconnect": true,
                "pathStyle": true
              },
              "usesLegacyStorage": {{(legacy ? "true" : "false")}},
              "addedAt": "2026-12-15T19:20:34.3478768+00:00",
              "removeFromMacWhenLocked": true
            }
          ]
        }
        """);
        new VaultSettings
        {
            StorageMode = "s3", Endpoint = "https://s3.example:9000", Bucket = "vault",
            AccessKey = DummyAccessKey, AutoReconnect = true,
        }.SaveToFile(P("settings.json"));
    }

    private static string? AccessKeyOnDisk(string vaultsPath) =>
        VaultProfilesStore.LoadOrMigrate(vaultsPath, null).Profiles.Single().Settings.AccessKey;

    [Fact]
    public void Load_copies_vault1_settings_from_settings_json_into_vaults_json()
    {
        WriteMonsterLayout();
        var settingsBefore = File.ReadAllText(P("settings.json"));
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        Assert.True(VaultProfilesStore.AdoptLegacySettings(store, P("settings.json")));
        store.Save(P("vaults.json"));

        Assert.Equal(DummyAccessKey, AccessKeyOnDisk(P("vaults.json")));
        Assert.Equal(settingsBefore, File.ReadAllText(P("settings.json"))); // never modified
        // Idempotent.
        var again = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        Assert.False(VaultProfilesStore.AdoptLegacySettings(again, P("settings.json")));
    }

    [Fact]
    public void Adopted_vaults_json_keeps_mac_keys_like_finderName()
    {
        WriteMonsterLayout();
        var text = File.ReadAllText(P("vaults.json")).Replace("\"name\": \"truenas-vault\",", "\"name\": \"truenas-vault\",\n      \"finderName\": \"CryptoMako - truenas\",");
        File.WriteAllText(P("vaults.json"), text);
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        Assert.True(VaultProfilesStore.AdoptLegacySettings(store, P("settings.json")));
        store.Save(P("vaults.json"));
        Assert.Contains("finderName", File.ReadAllText(P("vaults.json")));
        Assert.Contains("truenas-vault", File.ReadAllText(P("vaults.json")));
    }

    [Fact]
    public void Settings_json_without_access_key_does_not_blank_vaults_json()
    {
        WriteMonsterLayout();
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        store.Profiles[0].Settings.AccessKey = DummyAccessKey;
        store.Save(P("vaults.json"));
        new VaultSettings { Endpoint = "https://s3.example:9000", Bucket = "vault", AccessKey = "" }.SaveToFile(P("settings.json"));
        store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        VaultProfilesStore.AdoptLegacySettings(store, P("settings.json"));
        Assert.Equal(DummyAccessKey, store.Profiles[0].Settings.AccessKey);
    }

    [Fact]
    public void Vault1_reads_vaults_json_when_settings_json_is_gone()
    {
        WriteMonsterLayout();
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        VaultProfilesStore.AdoptLegacySettings(store, P("settings.json"));
        store.Save(P("vaults.json"));
        File.Delete(P("settings.json"));

        var reloaded = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        var s = VaultProfilesStore.SettingsFor(reloaded.Profiles[0], P("settings.json"));
        Assert.Equal(DummyAccessKey, s.AccessKey);
        Assert.Equal("vault", s.Bucket);
    }

    [Fact]
    public void Vault1_still_falls_back_to_settings_json_when_vaults_json_entry_is_empty()
    {
        WriteMonsterLayout();
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        // Entry has endpoint/bucket, so it is not "empty"; the fallback only applies to an entry without connection values.
        store.Profiles[0].Settings = new VaultSettings();
        var s = VaultProfilesStore.SettingsFor(store.Profiles[0], P("settings.json"));
        Assert.Equal(DummyAccessKey, s.AccessKey);
    }

    [Fact]
    public void Legacy_secret_is_copied_to_per_vault_account_and_old_entry_kept()
    {
        WriteMonsterLayout();
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        var secrets = new MemoryStore();
        secrets.Map[SecretAccounts.SecretKey] = DummySecret;

        var copied = VaultSecrets.MigrateLegacySecrets(secrets, store);
        var perVault = $"{SecretAccounts.SecretKey}.{VaultId}";
        Assert.Equal(new[] { perVault }, copied);
        Assert.Equal(DummySecret, secrets.Map[perVault]);
        Assert.Equal(DummySecret, secrets.Map[SecretAccounts.SecretKey]); // old entry not deleted
        // Second run does nothing.
        Assert.Empty(VaultSecrets.MigrateLegacySecrets(secrets, store));
        Assert.Equal(DummySecret, VaultSecrets.Get(secrets, SecretAccounts.SecretKey, store.Profiles[0]));
    }

    [Fact]
    public void Failed_copy_keeps_old_entry_and_secret_still_readable()
    {
        WriteMonsterLayout();
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        var secrets = new MemoryStore { FailWrites = true };
        secrets.Map[SecretAccounts.SecretKey] = DummySecret;
        Assert.Empty(VaultSecrets.MigrateLegacySecrets(secrets, store));
        Assert.Equal(DummySecret, secrets.Map[SecretAccounts.SecretKey]);
        Assert.Equal(DummySecret, VaultSecrets.Get(secrets, SecretAccounts.SecretKey, store.Profiles[0]));
    }

    [Fact]
    public void Existing_per_vault_secret_is_not_overwritten_by_migration()
    {
        WriteMonsterLayout();
        var store = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        var secrets = new MemoryStore();
        secrets.Map[SecretAccounts.SecretKey] = "dummy-old";
        secrets.Map[$"{SecretAccounts.SecretKey}.{VaultId}"] = "dummy-new";
        Assert.Empty(VaultSecrets.MigrateLegacySecrets(secrets, store));
        Assert.Equal("dummy-new", VaultSecrets.Get(secrets, SecretAccounts.SecretKey, store.Profiles[0]));
    }

    [Fact]
    public void Saving_vault1_secret_writes_per_vault_and_legacy_accounts()
    {
        var legacy = new VaultProfile { Id = VaultId, Name = "truenas-vault", UsesLegacyStorage = true };
        var secrets = new MemoryStore();
        VaultSecrets.Set(secrets, SecretAccounts.SecretKey, legacy, "dummy-changed");
        Assert.Equal("dummy-changed", secrets.Map[$"{SecretAccounts.SecretKey}.{VaultId}"]);
        Assert.Equal("dummy-changed", secrets.Map[SecretAccounts.SecretKey]);
    }

    // ---- app level (MainViewModel) ------------------------------------------------------

    private static void ResetIsolatedConfig()
    {
        foreach (var f in new[] { AppPaths.VaultsPath, AppPaths.SettingsPath, AppPaths.PreferencesPath })
            if (File.Exists(f)) File.Delete(f);
    }

    private void PlaceMonsterLayoutInIsolatedConfig()
    {
        ResetIsolatedConfig();
        Directory.CreateDirectory(AppPaths.ConfigDir);
        WriteMonsterLayout();
        File.Copy(P("vaults.json"), AppPaths.VaultsPath);
        File.Copy(P("settings.json"), AppPaths.SettingsPath);
    }

    [Fact]
    public async Task App_launch_migrates_then_save_and_restart_keep_access_key_and_secret()
    {
        PlaceMonsterLayoutInIsolatedConfig();
        var secrets = new MemoryStore();
        secrets.Map[SecretAccounts.SecretKey] = DummySecret;

        await using (var vm = new MainViewModel(secrets))
        {
            Assert.Equal(DummyAccessKey, vm.Settings.AccessKey);
            Assert.Equal(DummySecret, vm.Selected.Secret(SecretAccounts.SecretKey));
        }
        // Launch migrated: vaults.json now has the access key, secret is in the per-vault entry.
        Assert.Equal(DummyAccessKey, AccessKeyOnDisk(AppPaths.VaultsPath));
        Assert.Equal(DummySecret, secrets.Map[$"{SecretAccounts.SecretKey}.{VaultId}"]);
        Assert.Equal(DummySecret, secrets.Map[SecretAccounts.SecretKey]);

        // Save settings from the Vault tab (vault #1) and change the secret.
        await using (var vm = new MainViewModel(secrets))
        {
            vm.Settings.Region = "eu-test-1";
            vm.SaveSettings();
            vm.SaveSecretKeyToStore("dummy-secret-changed");
        }
        Assert.Equal(DummyAccessKey, AccessKeyOnDisk(AppPaths.VaultsPath));
        Assert.Equal("eu-test-1", VaultProfilesStore.LoadOrMigrate(AppPaths.VaultsPath, null).Profiles[0].Settings.Region);

        // Simulate reinstall / settings.json lost: only vaults.json and Credential Manager remain.
        File.Delete(AppPaths.SettingsPath);
        await using (var vm = new MainViewModel(secrets))
        {
            Assert.Equal(DummyAccessKey, vm.Settings.AccessKey);
            Assert.Equal("eu-test-1", vm.Settings.Region);
            Assert.Equal("dummy-secret-changed", vm.Selected.Secret(SecretAccounts.SecretKey));
        }
        ResetIsolatedConfig();
    }

    [Fact]
    public async Task App_restart_keeps_access_key_saved_for_vault1()
    {
        PlaceMonsterLayoutInIsolatedConfig();
        var secrets = new MemoryStore();
        await using (var vm = new MainViewModel(secrets))
        {
            vm.Settings.AccessKey = "example-access-id-0002";
            vm.SaveSettings();
        }
        await using (var vm = new MainViewModel(secrets))
            Assert.Equal("example-access-id-0002", vm.Settings.AccessKey);
        Assert.Equal("example-access-id-0002", AccessKeyOnDisk(AppPaths.VaultsPath));
        ResetIsolatedConfig();
    }
}
