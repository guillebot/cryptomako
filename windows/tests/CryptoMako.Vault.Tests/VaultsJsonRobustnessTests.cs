using System.Text.Json;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>vaults.json robustness shared with macOS/Linux: defaults, unknown keys kept, clear parse errors, whole-second UTC.</summary>
public sealed class VaultsJsonRobustnessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cm-vaultsjson-" + Guid.NewGuid().ToString("N"));
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
    public VaultsJsonRobustnessTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private string P(string n) => Path.Combine(_dir, n);

    private string Fixture(string name) => File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "interop", "vaults-json", name));

    [Fact]
    public void MacOS_style_file_round_trips_and_keeps_unknown_keys()
    {
        var mac = Fixture("macos.json");
        File.WriteAllText(P("vaults.json"), mac);
        var v = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        var p = Assert.Single(v.Profiles);
        Assert.Equal("Home", p.Name);
        Assert.True(p.RemoveFromMacWhenLocked);
        Assert.True(p.Settings.AutoReconnect);
        Assert.NotNull(p.ExtraKeys);
        Assert.Equal("CryptoMako - Home", p.ExtraKeys!["finderName"].GetString());

        v.Save(P("vaults.json"));
        var saved = File.ReadAllText(P("vaults.json"));
        using var doc = JsonDocument.Parse(saved);
        var sp = doc.RootElement.GetProperty("profiles")[0];
        Assert.Equal("CryptoMako - Home", sp.GetProperty("finderName").GetString());
        Assert.True(sp.GetProperty("removeFromMacWhenLocked").GetBoolean());
        Assert.Equal("2026-12-15T21:10:00Z", sp.GetProperty("addedAt").GetString());
        Assert.Equal("6B1D7E0A-3C1F-4C55-9B7A-2F0E9D1C4A11", doc.RootElement.GetProperty("defaultVaultID").GetString());

        var again = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        Assert.Equal("CryptoMako - Home", again.Profiles[0].ExtraKeys!["finderName"].GetString());
    }

    [Fact]
    public void Missing_optional_fields_get_defaults()
    {
        File.WriteAllText(P("vaults.json"), Fixture("minimal.json"));
        var v = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        var p = Assert.Single(v.Profiles);
        Assert.Equal("Minimal", p.Name);
        Assert.Equal("s3", p.Settings.StorageMode);
        Assert.Equal("us-east-1", p.Settings.Region);
        Assert.True(p.Settings.PathStyle);
        Assert.False(p.Settings.AutoReconnect);
        Assert.False(p.UsesLegacyStorage);
        Assert.False(p.RemoveFromMacWhenLocked);
        Assert.Null(p.DomainIdentifier);
        Assert.Equal("", p.Settings.Prefix);
        Assert.Equal(1, v.Version);
    }

    [Fact]
    public void Windows_fractional_addedAt_is_saved_as_whole_second_utc()
    {
        File.WriteAllText(P("vaults.json"), Fixture("windows.json"));
        var v = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        v.Save(P("vaults.json"));
        using var doc = JsonDocument.Parse(File.ReadAllText(P("vaults.json")));
        Assert.Equal("2026-12-15T21:19:07Z", doc.RootElement.GetProperty("profiles")[0].GetProperty("addedAt").GetString());
    }

    [Fact]
    public void New_profile_addedAt_has_no_fractional_seconds()
    {
        var v = new VaultProfilesStore();
        var p = v.Add("Fresh", new VaultSettings { Bucket = "b" });
        Assert.Equal(0, p.AddedAt.Millisecond);
        Assert.Equal(TimeSpan.Zero, p.AddedAt.Offset);
        v.Save(P("vaults.json"));
        using var doc = JsonDocument.Parse(File.ReadAllText(P("vaults.json")));
        var s = doc.RootElement.GetProperty("profiles")[0].GetProperty("addedAt").GetString()!;
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", s);
    }

    [Theory]
    [InlineData("{truncated")]
    [InlineData("[]")]
    [InlineData("{\"profiles\": \"nope\"}")]
    [InlineData("null")]
    public void Parse_failure_throws_clear_error_and_leaves_file_untouched(string bad)
    {
        File.WriteAllText(P("vaults.json"), bad);
        File.WriteAllText(P("settings.json"), "{\"endpoint\":\"https://e\",\"bucket\":\"b\",\"accessKey\":\"AK\"}");
        var ex = Assert.Throws<VaultProfilesFormatException>(() => VaultProfilesStore.LoadOrMigrate(P("vaults.json"), P("settings.json")));
        Assert.Contains("Cannot read the vault list", ex.Message);
        Assert.Contains("left unchanged", ex.Message);
        Assert.Equal(bad, File.ReadAllText(P("vaults.json")));
        Assert.Empty(Directory.GetFiles(_dir, "vaults.json.unreadable-*"));
    }

    [Fact]
    public void LoadOrReport_returns_read_only_store_that_refuses_to_save()
    {
        File.WriteAllText(P("vaults.json"), "{truncated");
        var v = VaultProfilesStore.LoadOrReport(P("vaults.json"), null);
        Assert.NotNull(v.LoadError);
        Assert.Empty(v.Profiles);
        Assert.Throws<VaultProfilesFormatException>(() => v.Save(P("vaults.json")));
        Assert.Equal("{truncated", File.ReadAllText(P("vaults.json")));
    }

    [Fact]
    public void Unknown_settings_keys_are_kept()
    {
        const string json = """
        {"version":1,"futureTopLevel":{"a":1},"profiles":[{"id":"X","name":"X","settings":{"bucket":"b","futureSetting":true}}]}
        """;
        File.WriteAllText(P("vaults.json"), json);
        var v = VaultProfilesStore.LoadOrMigrate(P("vaults.json"), null);
        v.Save(P("vaults.json"));
        using var doc = JsonDocument.Parse(File.ReadAllText(P("vaults.json")));
        Assert.Equal(1, doc.RootElement.GetProperty("futureTopLevel").GetProperty("a").GetInt32());
        Assert.True(doc.RootElement.GetProperty("profiles")[0].GetProperty("settings").GetProperty("futureSetting").GetBoolean());
    }
}
