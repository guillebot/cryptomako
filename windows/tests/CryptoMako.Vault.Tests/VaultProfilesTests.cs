using System.Text.Json;
using Xunit;

namespace CryptoMako.Vault.Tests;

public sealed class VaultProfilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cm-vaults-" + Guid.NewGuid().ToString("N"));

    public VaultProfilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string P(string name) => Path.Combine(_dir, name);

    private sealed class MemoryStore : ISecretStore
    {
        public readonly Dictionary<string, string> Map = new();
        public bool IsPersistent => true;
        public string? GetSecret(string account) => Map.TryGetValue(account, out var v) ? v : null;
        public void SetSecret(string account, string value) => Map[account] = value;
        public void DeleteSecret(string account) => Map.Remove(account);
    }

    [Fact]
    public void Migrates_settings_json_into_vault_1_idempotently()
    {
        new VaultSettings { Endpoint = "https://s3.example", Bucket = "photos", AccessKey = "AK" }.SaveToFile(P("settings.json"));
        var before = File.ReadAllText(P("settings.json"));

        var first = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        var p = Assert.Single(first.Profiles);
        Assert.Equal("CryptoMako", p.Name);
        Assert.True(p.UsesLegacyStorage);
        Assert.Equal("photos", p.Settings.Bucket);

        var again = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        Assert.Equal(p.Id, Assert.Single(again.Profiles).Id);
        Assert.Equal(before, File.ReadAllText(P("settings.json"))); // never modified

        // Vault #1 keeps its settings in vaults.json like every other vault (older builds followed
        // settings.json live, which lost the access key when settings.json went missing).
        new VaultSettings { Endpoint = "https://s3.example", Bucket = "photos2", AccessKey = "AK" }.SaveToFile(P("settings.json"));
        Assert.Equal("photos", VaultProfilesStore.SettingsFor(again.Profiles[0], P("settings.json")).Bucket);
        // ...unless its vaults.json entry has no connection values yet.
        again.Profiles[0].Settings = new VaultSettings();
        Assert.Equal("photos2", VaultProfilesStore.SettingsFor(again.Profiles[0], P("settings.json")).Bucket);
    }

    [Fact]
    public void Migrated_vault_keeps_existing_secrets_no_reentry()
    {
        new VaultSettings { Endpoint = "https://s3.example", Bucket = "b", AccessKey = "AK" }.SaveToFile(P("settings.json"));
        var store = new MemoryStore();
        store.SetSecret(SecretAccounts.Password, "existing-pass");
        var v = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json"));
        // Vault #1 now has its own per-vault account; the old unsuffixed entry is still read.
        Assert.Equal($"{SecretAccounts.Password}.{v.Default!.Id}", VaultSecrets.Account(SecretAccounts.Password, v.Default));
        Assert.Equal("existing-pass", VaultSecrets.Get(store, SecretAccounts.Password, v.Default));
    }

    [Fact]
    public void Fresh_install_has_no_vaults_and_writes_nothing()
    {
        var v = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("missing.json"));
        Assert.Empty(v.Profiles);
        Assert.Null(v.Default);
        Assert.False(File.Exists(P("vaults.json")));
    }

    [Fact]
    public void Unreadable_vaults_json_is_left_unchanged_and_reported()
    {
        File.WriteAllText(P("vaults.json"), "{truncated");
        Assert.Throws<VaultProfilesFormatException>(() => VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("missing.json")));
        Assert.Equal("{truncated", File.ReadAllText(P("vaults.json")));
        Assert.Empty(Directory.GetFiles(_dir, "vaults.json.unreadable-*"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("...")]
    [InlineData(".hidden")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("tab\tname")]
    [InlineData("12345678901234567890123456789012345678901")]
    [InlineData("workphotos")]
    [InlineData("WORK  PHOTOS")]
    public void Name_rules_reject(string name) =>
        Assert.NotNull(VaultProfilesStore.NameProblem(name, ["Work Photos"]));

    [Theory]
    [InlineData("Family")]
    [InlineData("Photos (2026)")]
    [InlineData("a-b_c.d")]
    [InlineData("Café")]
    [InlineData("1234567890123456789012345678901234567890")]
    public void Name_rules_accept(string name) =>
        Assert.Null(VaultProfilesStore.NameProblem(name, ["Work Photos"]));

    [Fact]
    public void Suggested_name_defaults_to_bucket_and_is_unique()
    {
        Assert.Equal("work photos 2", VaultProfilesStore.SuggestName(new VaultSettings { Bucket = "work photos" }, ["Work Photos"]));
        Assert.Equal("b-y", VaultProfilesStore.SuggestName(new VaultSettings { Bucket = "b", Prefix = "x/y/" }, []));
        Assert.Equal("Vault", VaultProfilesStore.SuggestName(new VaultSettings(), []));
    }

    [Fact]
    public void Add_remove_rename_use_round_trip_through_disk()
    {
        var v = new VaultProfilesStore();
        var a = v.Add(null, new VaultSettings { Endpoint = "https://e", Bucket = "alpha", AccessKey = "k", Region = "" });
        Assert.Equal("alpha", a.Name);
        Assert.Equal("us-east-1", a.Settings.Region);
        Assert.Throws<InvalidOperationException>(() => v.Add("ALPHA", new VaultSettings { Bucket = "x" }));
        var b = v.Add("Beta", new VaultSettings { Bucket = "beta", Prefix = "p" });
        Assert.Equal("p/", b.Settings.Prefix);
        v.Use("beta");
        Assert.Equal(b.Id, v.Default!.Id);
        Assert.Throws<InvalidOperationException>(() => v.Rename(b.Id, "alpha"));
        v.Rename("Beta", "Gamma (2)");
        Assert.Equal(b.Id, v.Find("gamma(2)").Id);
        v.Save(P("vaults.json"));

        var loaded = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        Assert.Equal(2, loaded.Profiles.Count);
        Assert.Equal("Gamma (2)", loaded.Default!.Name);
        using (var doc = JsonDocument.Parse(File.ReadAllText(P("vaults.json"))))
        {
            Assert.False(doc.RootElement.TryGetProperty("Default", out _));
            Assert.Equal(b.Id, doc.RootElement.GetProperty("defaultVaultID").GetString());
        }

        loaded.Remove("Gamma (2)");
        Assert.Null(loaded.DefaultVaultId);
        Assert.Equal(a.Id, loaded.Default!.Id);
        Assert.Throws<InvalidOperationException>(() => loaded.Find("nope"));
    }

    [Fact]
    public void Reads_the_macOS_vaults_json_shape()
    {
        const string mac = """
        {"defaultVaultID":"B","profiles":[
          {"addedAt":"2026-12-11T10:00:00Z","domainIdentifier":"cryptomako.x","id":"A","name":"CryptoMako",
           "settings":{"accessKey":"AK","autoReconnect":true,"bucket":"b","endpoint":"https://e","prefix":"","region":"us-east-1","storageMode":"s3"},"usesLegacyStorage":true},
          {"addedAt":"2026-12-11T10:00:00Z","id":"B","name":"Work",
           "settings":{"accessKey":"AK","autoReconnect":false,"bucket":"w","endpoint":"https://e","prefix":"p/","region":"us-east-1","storageMode":"s3"},"usesLegacyStorage":false}],
         "syncVolumeVaultID":"A","version":1}
        """;
        File.WriteAllText(P("vaults.json"), mac);
        var v = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        Assert.Equal(2, v.Profiles.Count);
        Assert.Equal("Work", v.Default!.Name);
        Assert.Equal("cryptomako.x", v.Profiles[0].DomainIdentifier);
        Assert.Equal("A", v.SyncVolumeVaultId);
    }

    [Fact]
    public void Per_vault_secrets_are_isolated_and_removed_with_the_vault()
    {
        var store = new MemoryStore();
        var v = new VaultProfilesStore();
        var legacy = new VaultProfile { Name = "CryptoMako", UsesLegacyStorage = true };
        v.Profiles.Add(legacy);
        var work = v.Add("Work Photos", new VaultSettings { Bucket = "w" });
        VaultSecrets.Set(store, SecretAccounts.Password, legacy, "one");
        VaultSecrets.Set(store, SecretAccounts.Password, work, "two");
        VaultSecrets.Set(store, SecretAccounts.SecretKey, work, "sk");
        Assert.Equal($"CRYPTOMAKO_PASSWORD.{work.Id}", VaultSecrets.Account(SecretAccounts.Password, work));
        Assert.Equal("one", VaultSecrets.Get(store, SecretAccounts.Password, legacy));
        Assert.Equal("two", VaultSecrets.Get(store, SecretAccounts.Password, work));

        VaultSecrets.DeleteAll(store, work);
        Assert.Null(store.GetSecret(VaultSecrets.Account(SecretAccounts.Password, work)));
        Assert.Null(store.GetSecret(VaultSecrets.Account(SecretAccounts.SecretKey, work)));
        VaultSecrets.DeleteAll(store, legacy); // never touches vault #1's legacy accounts
        Assert.Equal("one", store.GetSecret(SecretAccounts.Password));
    }

    [Fact]
    public void Per_vault_env_override_wins()
    {
        var work = new VaultProfile { Name = "Work Photos-1 (é)" };
        var env = VaultSecrets.EnvName(SecretAccounts.Password, work);
        Assert.Equal("CRYPTOMAKO_PASSWORD_WORK_PHOTOS_1_E", env);
        var store = new MemoryStore();
        VaultSecrets.Set(store, SecretAccounts.Password, work, "stored");
        Environment.SetEnvironmentVariable(env, "from-env");
        try
        {
            Assert.Equal("from-env", VaultSecrets.Get(store, SecretAccounts.Password, work));
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
        }
        Assert.Equal("stored", VaultSecrets.Get(store, SecretAccounts.Password, work));
    }
}
