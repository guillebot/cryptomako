using System.Text;
using System.Text.Json;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Share/import round trip against the canonical vectors in fixtures/vault-share/v1.json
/// (docs/vault-share-format.md). Windows' share codec (VaultSharePayload) lands with PR #129;
/// until then these tests pin the format itself and the import into vaults.json (macOS-compatible
/// keys), so the codec has a fixed target. Dummy values only; temp files only.
/// </summary>
public sealed class VaultShareFixtureTests
{
    private const string Prefix = "cryptomako-vault:1:";

    private static JsonElement Fixture()
    {
        var path = Path.Combine(TestSyncRoot.RepoRoot, "fixtures", "vault-share", "v1.json");
        Assert.True(File.Exists(path), "missing " + path);
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }

    public static IEnumerable<object[]> Vectors() =>
        Fixture().GetProperty("vectors").EnumerateArray().Select(v => new object[] { v.GetProperty("name").GetString()! });

    private static JsonElement Vector(string name) =>
        Fixture().GetProperty("vectors").EnumerateArray().Single(v => v.GetProperty("name").GetString() == name);

    private static byte[] Base64UrlDecode(string s)
    {
        s = s.Trim().Replace('-', '+').Replace('_', '/');
        s = s.TrimEnd('=');
        s += new string('=', (4 - s.Length % 4) % 4);
        return Convert.FromBase64String(s);
    }

    private static string Base64UrlEncode(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads a share string with the documented defaults; unknown keys ignored.</summary>
    private static Dictionary<string, object> Read(string share)
    {
        share = share.Trim();
        Assert.StartsWith(Prefix, share, StringComparison.Ordinal);
        var json = JsonDocument.Parse(Base64UrlDecode(share[Prefix.Length..])).RootElement;
        string Str(string k, string d = "") => json.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : d;
        var version = json.TryGetProperty("v", out var vv) ? vv.GetInt32() : 1;
        Assert.Equal(1, version);
        return new Dictionary<string, object>
        {
            ["v"] = version,
            ["name"] = Str("name"),
            ["endpoint"] = Str("endpoint"),
            ["region"] = Str("region", "us-east-1"),
            ["bucket"] = Str("bucket"),
            ["prefix"] = Str("prefix"),
            ["pathStyle"] = !json.TryGetProperty("pathStyle", out var ps) || ps.ValueKind != JsonValueKind.False,
            ["accessKeyId"] = Str("accessKeyId"),
            ["secretAccessKey"] = Str("secretAccessKey"),
            ["vaultPassword"] = Str("vaultPassword"),
        };
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Payload_decodes_to_the_vector_json_and_fields(string name)
    {
        var v = Vector(name);
        var payload = v.GetProperty("payload").GetString()!;
        Assert.StartsWith(Prefix, payload, StringComparison.Ordinal);
        Assert.DoesNotContain("=", payload[Prefix.Length..]);
        Assert.Equal(v.GetProperty("json").GetString(), Encoding.UTF8.GetString(Base64UrlDecode(payload[Prefix.Length..])));

        var got = Read(payload);
        foreach (var f in v.GetProperty("fields").EnumerateObject())
        {
            object expected = f.Value.ValueKind switch
            {
                JsonValueKind.Number => f.Value.GetInt32(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => f.Value.GetString()!,
            };
            Assert.Equal(expected, got[f.Name]);
        }
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Encoding_the_vector_json_reproduces_the_payload_and_padding_is_accepted(string name)
    {
        var v = Vector(name);
        var json = v.GetProperty("json").GetString()!;
        var payload = v.GetProperty("payload").GetString()!;
        Assert.Equal(payload, Prefix + Base64UrlEncode(Encoding.UTF8.GetBytes(json)));
        // Readers accept padding and surrounding whitespace.
        var padded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).Replace('+', '-').Replace('/', '_');
        Assert.Equal(Read(payload), Read("  " + Prefix + padded + "\n"));
    }

    [Fact]
    public void Other_versions_are_rejected()
    {
        var json = Encoding.UTF8.GetBytes("{\"v\":2,\"name\":\"x\",\"endpoint\":\"https://e.invalid\",\"bucket\":\"b\"}");
        Assert.ThrowsAny<Exception>(() => Read(Prefix + Base64UrlEncode(json)));
        Assert.ThrowsAny<Exception>(() => Read("cryptomako-vault:2:" + Base64UrlEncode(json)));
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Import_round_trips_through_vaults_json_with_macos_keys(string name)
    {
        var f = Read(Vector(name).GetProperty("payload").GetString()!);
        var dir = Path.Combine(Path.GetTempPath(), "cm-share-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "vaults.json");
            var store = new VaultProfilesStore();
            store.Add("Test Vault", new VaultSettings { Endpoint = "https://other.invalid", Bucket = "x" });
            // Import always creates a new vault; a used name gets a number.
            var importName = (string)f["name"] == "Test Vault" ? "Test Vault 2" : (string)f["name"];
            // Windows vault names double as folder names: characters Windows forbids (e.g. "Edge?")
            // are replaced on import, as #129's importer does.
            if (VaultProfilesStore.NameProblem(importName, Array.Empty<string>()) is not null)
                importName = string.Concat(importName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));
            Assert.Null(VaultProfilesStore.NameProblem(importName, Array.Empty<string>()));
            var p = store.Add(importName, new VaultSettings
            {
                StorageMode = "s3",
                Endpoint = (string)f["endpoint"],
                Region = (string)f["region"],
                Bucket = (string)f["bucket"],
                Prefix = (string)f["prefix"],
                AccessKey = (string)f["accessKeyId"],
                PathStyle = (bool)f["pathStyle"],
            });
            store.Save(path);

            var raw = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
            var saved = raw.GetProperty("profiles").EnumerateArray().Single(e => e.GetProperty("id").GetString() == p.Id);
            var s = saved.GetProperty("settings");
            Assert.Equal((string)f["endpoint"], s.GetProperty("endpoint").GetString());
            Assert.Equal((string)f["bucket"], s.GetProperty("bucket").GetString());
            Assert.Equal((string)f["region"], s.GetProperty("region").GetString());
            Assert.Equal((string)f["accessKeyId"], s.GetProperty("accessKey").GetString());
            // Secrets never land in vaults.json.
            var text = File.ReadAllText(path);
            if (((string)f["secretAccessKey"]).Length > 0) Assert.DoesNotContain((string)f["secretAccessKey"], text);
            if (((string)f["vaultPassword"]).Length > 0) Assert.DoesNotContain((string)f["vaultPassword"], text);

            var back = VaultProfilesStore.LoadOrMigrate(path, null);
            var q = back.Find(p.Id);
            Assert.Equal(importName, q.Name);
            Assert.Equal((bool)f["pathStyle"], q.Settings.PathStyle);
            Assert.Equal(((string)f["prefix"]).Trim('/'), q.Settings.Prefix.Trim('/'));
            Assert.NotEqual("default", q.SyncRootAccount);
            Assert.False(q.UsesLegacyStorage);
        }
        finally
        {
            TestSyncRoot.TryDeleteTree(dir);
        }
    }
}
