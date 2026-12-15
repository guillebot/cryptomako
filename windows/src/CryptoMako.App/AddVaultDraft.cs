using System.Text.Json;
using System.Text.Json.Serialization;
using CryptoMako.Vault;

namespace CryptoMako.App;

/// <summary>
/// Non-secret fields of the Add Vault window, autosaved so a half-filled form survives closing the window
/// (macOS 1.2.x). Passwords and the S3 secret key are never written here.
/// </summary>
public sealed class AddVaultDraft
{
    [JsonPropertyName("createNew")] public bool CreateNew { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("storageMode")] public string StorageMode { get; set; } = "s3";
    [JsonPropertyName("localVaultPath")] public string LocalVaultPath { get; set; } = "";
    [JsonPropertyName("endpoint")] public string Endpoint { get; set; } = "";
    [JsonPropertyName("region")] public string Region { get; set; } = "us-east-1";
    [JsonPropertyName("bucket")] public string Bucket { get; set; } = "";
    [JsonPropertyName("prefix")] public string Prefix { get; set; } = "";
    [JsonPropertyName("accessKey")] public string AccessKey { get; set; } = "";
    [JsonPropertyName("pathStyle")] public bool PathStyle { get; set; } = true;
    [JsonPropertyName("autoReconnect")] public bool AutoReconnect { get; set; }
    [JsonPropertyName("removeFromMacWhenLocked")] public bool RemoveFromPcWhenLocked { get; set; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AddVaultDraft FromSettings(VaultSettings s) => new()
    {
        StorageMode = s.StorageMode,
        LocalVaultPath = s.LocalVaultPath,
        Endpoint = s.Endpoint,
        Region = s.Region,
        Bucket = s.Bucket,
        Prefix = s.Prefix,
        AccessKey = s.AccessKey,
        PathStyle = s.PathStyle,
        AutoReconnect = s.AutoReconnect,
    };

    public VaultSettings ToSettings() => new()
    {
        StorageMode = string.IsNullOrWhiteSpace(StorageMode) ? "s3" : StorageMode,
        LocalVaultPath = LocalVaultPath.Trim(),
        Endpoint = Endpoint.Trim(),
        Region = string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region.Trim(),
        Bucket = Bucket.Trim(),
        Prefix = Prefix.Trim(),
        AccessKey = AccessKey.Trim(),
        PathStyle = PathStyle,
        AutoReconnect = AutoReconnect,
    };

    public static AddVaultDraft? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AddVaultDraft>(File.ReadAllText(path), Options) : null;
        }
        catch
        {
            return null; // a damaged draft is just dropped
        }
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, Options));
        }
        catch
        {
            /* best effort */
        }
    }

    public static void Delete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
