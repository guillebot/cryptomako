using System.Text.Json;
using CryptoMako.App;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Share vault / Import vault (cryptomako-vault:1, docs/vault-share-format.md). Uses a fake secret store and the
/// isolated temp app-data folders only: never the real Credential Manager or vaults.json.
/// </summary>
public sealed class VaultShareTests : IDisposable
{
    // Dummy values only.
    private const string DummySecret = "TEST-SECRET-NOT-REAL";
    private const string DummyPassword = "dummy-vault-password";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cm-share-" + Guid.NewGuid().ToString("N"));

    public VaultShareTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class MemoryStore : ISecretStore
    {
        public readonly Dictionary<string, string> Map = new();
        public bool IsPersistent => true;
        public string? GetSecret(string account) => Map.TryGetValue(account, out var v) ? v : null;
        public void SetSecret(string account, string value) => Map[account] = value;
        public void DeleteSecret(string account) => Map.Remove(account);
    }

    private static string Unique(string prefix = "Share") => prefix + " " + Guid.NewGuid().ToString("N")[..8];

    private static VaultSharePayload Sample() => new()
    {
        Name = "Test Vault",
        Endpoint = "https://s3.example.invalid:9000",
        Region = "us-east-1",
        Bucket = "test-bucket",
        VaultPrefix = "photos/",
        PathStyle = true,
        AccessKeyId = "TESTACCESSKEY0000000",
        SecretAccessKey = DummySecret,
        VaultPassword = DummyPassword,
    };

    private static string Payload(string json) => VaultSharePayload.Prefix + VaultSharePayload.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(json));

    // ---- codec ---------------------------------------------------------------------------

    [Fact]
    public void Codec_round_trips()
    {
        var s = Sample().Encode();
        Assert.StartsWith("cryptomako-vault:1:", s);
        Assert.DoesNotContain("=", s);
        Assert.DoesNotContain("+", s[VaultSharePayload.Prefix.Length..]);
        Assert.DoesNotContain("/", s[VaultSharePayload.Prefix.Length..]);
        Assert.Equal(Sample(), VaultSharePayload.Decode(s));
        Assert.Equal(Sample(), VaultSharePayload.Decode("  \n" + s + "\r\n "));
    }

    [Fact]
    public void Encode_matches_documented_example()
    {
        Assert.Equal(
            "cryptomako-vault:1:eyJhY2Nlc3NLZXlJZCI6IlRFU1RBQ0NFU1NLRVkwMDAwMDAwIiwiYnVja2V0IjoidGVzdC1idWNrZXQiLCJlbmRwb2ludCI6Imh0dHBzOi8vczMuZXhhbXBsZS5pbnZhbGlkOjkwMDAiLCJuYW1lIjoiVGVzdCBWYXVsdCIsInBhdGhTdHlsZSI6dHJ1ZSwicHJlZml4IjoicGhvdG9zLyIsInJlZ2lvbiI6InVzLWVhc3QtMSIsInNlY3JldEFjY2Vzc0tleSI6IlRFU1QtU0VDUkVULU5PVC1SRUFMIiwidiI6MSwidmF1bHRQYXNzd29yZCI6ImR1bW15LXZhdWx0LXBhc3N3b3JkIn0",
            Sample().Encode());
    }

    [Fact]
    public void Unknown_fields_are_ignored_and_path_style_false_is_kept()
    {
        var p = VaultSharePayload.Decode(Payload(
            "{\"name\":\"U\",\"endpoint\":\"https://s3.example.invalid\",\"bucket\":\"b\",\"pathStyle\":false,\"futureOption\":{\"x\":[1,2]},\"zzz\":null,\"v\":1}"));
        Assert.False(p.PathStyle);
        Assert.Equal("U", p.Name);
    }

    [Fact]
    public void Missing_optional_fields_use_add_vault_defaults()
    {
        var p = VaultSharePayload.Decode(Payload("{\"bucket\":\"b2\",\"endpoint\":\"https://s3.example.invalid\",\"name\":\"Edge?\",\"v\":1}"));
        Assert.Equal("", p.VaultPrefix);
        Assert.Equal("us-east-1", p.Region);
        Assert.True(p.PathStyle);
        Assert.Equal("", p.AccessKeyId);
        Assert.Equal("", p.SecretAccessKey);
        Assert.Equal("", p.VaultPassword);
        var noVersion = VaultSharePayload.Decode(Payload("{\"bucket\":\"b2\",\"endpoint\":\"https://s3.example.invalid\",\"name\":\"Edge\"}"));
        Assert.Equal("us-east-1", noVersion.Region);
    }

    [Fact]
    public void Padded_base64_is_accepted()
    {
        var json = "{\"bucket\":\"b2\",\"endpoint\":\"https://s3.example.invalid\",\"name\":\"Edge?\",\"v\":1}";
        var padded = VaultSharePayload.Prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json)).Replace('+', '-').Replace('/', '_');
        Assert.EndsWith("=", padded);
        Assert.Equal("Edge?", VaultSharePayload.Decode(padded).Name);
    }

    [Theory]
    [InlineData("https://example.invalid/not-a-share")]
    [InlineData("")]
    [InlineData("cryptomako-vault:1:")]
    public void Not_a_share_string_is_rejected_plainly(string input)
    {
        var ex = Assert.Throws<VaultSharePayload.ShareFormatException>(() => VaultSharePayload.Decode(input));
        Assert.NotEmpty(ex.Message);
    }

    [Fact]
    public void Other_versions_are_rejected_as_unsupported()
    {
        var ex = Assert.Throws<VaultSharePayload.ShareFormatException>(() => VaultSharePayload.Decode("cryptomako-vault:2:abc"));
        Assert.Contains("version 2", ex.Message);
        var inner = Assert.Throws<VaultSharePayload.ShareFormatException>(() =>
            VaultSharePayload.Decode(Payload("{\"bucket\":\"b\",\"endpoint\":\"https://e.invalid\",\"name\":\"n\",\"v\":3}")));
        Assert.Contains("version 3", inner.Message);
    }

    [Theory]
    [InlineData("cryptomako-vault:1:!!!!")]
    [InlineData("cryptomako-vault:1:a")]
    [InlineData("cryptomako-vault:1:ab=c")]
    [InlineData("cryptomako-vault:1:eyJub3QganNvbg")]
    public void Bad_base64_or_json_is_rejected_plainly(string input)
    {
        var ex = Assert.Throws<VaultSharePayload.ShareFormatException>(() => VaultSharePayload.Decode(input));
        Assert.Contains("damaged", ex.Message);
    }

    [Theory]
    [InlineData("{\"endpoint\":\"https://e.invalid\",\"bucket\":\"b\"}", "vault name")]
    [InlineData("{\"name\":\"n\",\"bucket\":\"b\"}", "endpoint")]
    [InlineData("{\"name\":\"n\",\"endpoint\":\"https://e.invalid\"}", "bucket")]
    public void Missing_required_fields_are_named(string json, string field)
    {
        var ex = Assert.Throws<VaultSharePayload.ShareFormatException>(() => VaultSharePayload.Decode(Payload(json)));
        Assert.Contains(field, ex.Message);
    }

    [Fact]
    public void Wrong_types_are_rejected()
    {
        Assert.Throws<VaultSharePayload.ShareFormatException>(() =>
            VaultSharePayload.Decode(Payload("{\"name\":\"n\",\"endpoint\":\"https://e.invalid\",\"bucket\":\"b\",\"pathStyle\":\"yes\"}")));
        Assert.Throws<VaultSharePayload.ShareFormatException>(() =>
            VaultSharePayload.Decode(Payload("{\"name\":5,\"endpoint\":\"https://e.invalid\",\"bucket\":\"b\"}")));
    }

    // ---- canonical fixture (fixtures/vault-share/v1.json, from macOS PR #128) -------------

    private static string? FindFixture()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "fixtures", "vault-share", "v1.json");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    [Fact]
    public void Canonical_fixture_vectors_round_trip()
    {
        var path = FindFixture();
        if (path is null)
            return; // TODO: fixture not on main yet (macOS PR #128). Once fixtures/vault-share/v1.json lands, this test runs it.
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var vectors = doc.RootElement.GetProperty("vectors");
        Assert.True(vectors.GetArrayLength() >= 3);
        foreach (var v in vectors.EnumerateArray())
        {
            var name = v.GetProperty("name").GetString();
            var decoded = VaultSharePayload.Decode(v.GetProperty("payload").GetString());
            var f = v.GetProperty("fields");
            Assert.Equal(f.GetProperty("name").GetString(), decoded.Name);
            Assert.Equal(f.GetProperty("endpoint").GetString(), decoded.Endpoint);
            Assert.Equal(f.GetProperty("region").GetString(), decoded.Region);
            Assert.Equal(f.GetProperty("bucket").GetString(), decoded.Bucket);
            Assert.Equal(f.GetProperty("prefix").GetString(), decoded.VaultPrefix);
            Assert.Equal(f.GetProperty("pathStyle").GetBoolean(), decoded.PathStyle);
            Assert.Equal(f.GetProperty("accessKeyId").GetString(), decoded.AccessKeyId);
            Assert.Equal(f.GetProperty("secretAccessKey").GetString(), decoded.SecretAccessKey);
            Assert.Equal(f.GetProperty("vaultPassword").GetString(), decoded.VaultPassword);
            // Re-encoding what was decoded gives a string that decodes to the same fields.
            Assert.Equal(decoded, VaultSharePayload.Decode(decoded.Encode()));
            if (name == "full") Assert.Equal(v.GetProperty("payload").GetString(), decoded.Encode());
        }
    }

    // ---- share details -------------------------------------------------------------------

    private MainViewModel NewVm(MemoryStore store) => new(store);

    [Fact]
    public void Share_details_read_per_vault_and_legacy_entries()
    {
        var store = new MemoryStore();
        var vm = NewVm(store);
        var first = vm.AddVault(Unique("First"), new VaultSettings { Endpoint = "https://s3.example.invalid", Bucket = "b1", AccessKey = "AK1" });
        first.UsesLegacyStorage = true;
        var second = vm.AddVault(Unique("Second"), new VaultSettings { Endpoint = "https://s3.example.invalid", Bucket = "b2", Prefix = "p/", AccessKey = "AK2", PathStyle = false },
            DummyPassword, DummySecret);
        store.SetSecret(SecretAccounts.SecretKey, "legacy-secret");
        store.SetSecret(SecretAccounts.Password, "legacy-pass");

        var d1 = vm.GetShareDetails(first.Id);
        Assert.Equal("legacy-secret", d1.SecretAccessKey);
        Assert.Equal("legacy-pass", d1.VaultPassword);

        var d2 = vm.GetShareDetails(second.Id);
        Assert.Equal(DummySecret, d2.SecretAccessKey);
        Assert.Equal(DummyPassword, d2.VaultPassword);
        Assert.False(d2.PathStyle);
        Assert.Equal("p/", d2.Prefix);
        var payload = VaultSharePayload.Decode(d2.ToPayload().Encode());
        Assert.Equal(second.Name, payload.Name);
        Assert.Equal(DummyPassword, payload.VaultPassword);
    }

    [Fact]
    public void Missing_password_is_left_out_unless_typed_in_the_share_window()
    {
        var store = new MemoryStore();
        var vm = NewVm(store);
        var p = vm.AddVault(Unique("NoPass"), new VaultSettings { Endpoint = "https://s3.example.invalid", Bucket = "b", AccessKey = "AK" }, null, DummySecret);
        var d = vm.GetShareDetails(p.Id);
        Assert.False(d.HasVaultPassword);
        Assert.Equal("", VaultSharePayload.Decode(d.ToPayload().Encode()).VaultPassword);
        Assert.Equal("typed-dummy", VaultSharePayload.Decode(d.ToPayload("typed-dummy").Encode()).VaultPassword);
    }

    // ---- import --------------------------------------------------------------------------

    private static Task<string?> Ok(VaultSettings s, string secret, string password, CancellationToken ct) => Task.FromResult<string?>(null);

    [Fact]
    public async Task Import_creates_new_vault_with_new_id_and_per_vault_secrets()
    {
        var store = new MemoryStore();
        var vm = NewVm(store);
        var existing = vm.AddVault(Unique("Existing"), new VaultSettings { Endpoint = "https://s3.example.invalid", Bucket = "x", AccessKey = "AK" });
        existing.UsesLegacyStorage = true;
        store.SetSecret(SecretAccounts.Password, "legacy-pass");
        store.SetSecret(SecretAccounts.SecretKey, "legacy-secret");
        var idsBefore = vm.VaultProfiles.Select(p => p.Id).ToHashSet();

        var sample = Sample() with { Name = Unique("Test Vault") };
        var imported = await vm.ImportVaultAsync(sample.Encode(), Ok);

        Assert.DoesNotContain(imported.Id, idsBefore);
        Assert.False(imported.UsesLegacyStorage);
        Assert.Equal(sample.Name, imported.Name);
        Assert.Equal("photos/", imported.Settings.Prefix);
        Assert.Equal("TESTACCESSKEY0000000", imported.Settings.AccessKey);
        Assert.True(imported.Settings.PathStyle);
        Assert.Equal(DummySecret, store.Map[$"{SecretAccounts.SecretKey}.{imported.Id}"]);
        Assert.Equal(DummyPassword, store.Map[$"{SecretAccounts.Password}.{imported.Id}"]);
        // Legacy entries of vault #1 untouched.
        Assert.Equal("legacy-pass", store.Map[SecretAccounts.Password]);
        Assert.Equal("legacy-secret", store.Map[SecretAccounts.SecretKey]);

        // vaults.json keeps the shared keys (macOS-compatible) and no secrets.
        var json = File.ReadAllText(AppPaths.VaultsPath);
        Assert.DoesNotContain(DummySecret, json);
        Assert.DoesNotContain(DummyPassword, json);
        using var doc = JsonDocument.Parse(json);
        var saved = doc.RootElement.GetProperty("profiles").EnumerateArray().Single(p => p.GetProperty("id").GetString() == imported.Id);
        Assert.Equal("s3", saved.GetProperty("settings").GetProperty("storageMode").GetString());
        Assert.True(saved.GetProperty("settings").GetProperty("pathStyle").GetBoolean());
    }

    [Fact]
    public async Task Import_keeps_path_style_false()
    {
        var vm = NewVm(new MemoryStore());
        var imported = await vm.ImportVaultAsync((Sample() with { Name = Unique(), PathStyle = false }).Encode(), Ok);
        Assert.False(imported.Settings.PathStyle);
    }

    [Fact]
    public async Task Import_dedupes_taken_names_with_a_number()
    {
        var vm = NewVm(new MemoryStore());
        var baseName = Unique("Test Vault");
        var sample = Sample() with { Name = baseName };
        vm.AddVault(baseName, new VaultSettings { Endpoint = "https://s3.example.invalid", Bucket = "x", AccessKey = "AK" });
        var a = await vm.ImportVaultAsync(sample.Encode(), Ok);
        var b = await vm.ImportVaultAsync(sample.Encode(), Ok);
        Assert.Equal(baseName + " 2", a.Name);
        Assert.Equal(baseName + " 3", b.Name);
        Assert.NotEqual(a.Id, b.Id);
        // Case and spaces are ignored, like Add Vault.
        var lower = baseName.ToLowerInvariant().Replace(" ", "");
        var c = await vm.ImportVaultAsync((Sample() with { Name = lower }).Encode(), Ok);
        Assert.Equal(lower + " 4", c.Name);
    }

    [Fact]
    public async Task Import_makes_invalid_names_valid()
    {
        var vm = NewVm(new MemoryStore());
        var p = await vm.ImportVaultAsync((Sample() with { Name = Unique("Edge") + "?" }).Encode(), Ok);
        Assert.StartsWith("Edge ", p.Name);
        Assert.EndsWith("-", p.Name);
    }

    [Fact]
    public async Task Import_without_password_saves_no_password()
    {
        var store = new MemoryStore();
        var vm = NewVm(store);
        var p = await vm.ImportVaultAsync((Sample() with { Name = Unique(), VaultPassword = "" }).Encode(), Ok);
        Assert.False(store.Map.ContainsKey($"{SecretAccounts.Password}.{p.Id}"));
        Assert.Equal(DummySecret, store.Map[$"{SecretAccounts.SecretKey}.{p.Id}"]);
    }

    [Fact]
    public async Task Failed_check_imports_nothing()
    {
        var store = new MemoryStore();
        var vm = NewVm(store);
        var before = vm.VaultProfiles.Count;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            vm.ImportVaultAsync((Sample() with { Name = Unique() }).Encode(), (s, k, p, ct) => Task.FromResult<string?>("No vault found.")));
        Assert.Equal("No vault found.", ex.Message);
        Assert.Equal(before, vm.VaultProfiles.Count);
        Assert.Empty(store.Map);
    }

    [Fact]
    public async Task Invalid_string_or_missing_keys_import_nothing()
    {
        var store = new MemoryStore();
        var vm = NewVm(store);
        var before = vm.VaultProfiles.Count;
        var checkedCalls = 0;
        Task<string?> Spy(VaultSettings s, string k, string p, CancellationToken ct) { checkedCalls++; return Task.FromResult<string?>(null); }
        await Assert.ThrowsAsync<VaultSharePayload.ShareFormatException>(() => vm.ImportVaultAsync("nonsense", Spy));
        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.ImportVaultAsync((Sample() with { Name = Unique(), SecretAccessKey = "" }).Encode(), Spy));
        Assert.Equal(0, checkedCalls);
        Assert.Equal(before, vm.VaultProfiles.Count);
        Assert.Empty(store.Map);
    }

    [Fact]
    public void Tests_never_touch_real_appdata()
    {
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(AppPaths.VaultsPath), StringComparison.OrdinalIgnoreCase);
    }
}
