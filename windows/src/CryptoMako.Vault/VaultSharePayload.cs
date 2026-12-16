using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CryptoMako.Vault;

/// <summary>
/// Cross-platform "Share vault" string (docs/vault-share-format.md, macOS 1.2.11):
///
///     cryptomako-vault:1: + base64url (no padding) of UTF-8 JSON
///     {"v":1,"name","endpoint","region","bucket","prefix","pathStyle","accessKeyId","secretAccessKey","vaultPassword"}
///
/// The payload is NOT encrypted: anyone who sees the string or its QR code has the vault password and the
/// S3 secret key.
/// </summary>
public sealed record VaultSharePayload
{
    public const string Scheme = "cryptomako-vault:";
    public const string Prefix = "cryptomako-vault:1:";
    public const int Version = 1;
    public const string DefaultRegion = "us-east-1";
    public const bool DefaultPathStyle = true;

    public string Name { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public string Region { get; init; } = DefaultRegion;
    public string Bucket { get; init; } = "";
    /// <summary>Folder in the bucket ("" = bucket root).</summary>
    public string VaultPrefix { get; init; } = "";
    public bool PathStyle { get; init; } = DefaultPathStyle;
    public string AccessKeyId { get; init; } = "";
    public string SecretAccessKey { get; init; } = "";
    public string VaultPassword { get; init; } = "";

    /// <summary>Plain-language parse failure (safe to show to the user; never contains secrets).</summary>
    public sealed class ShareFormatException : Exception
    {
        public ShareFormatException(string message) : base(message) { }
    }

    // ---- encode --------------------------------------------------------------------------

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep "/" and non-ASCII as-is, like the macOS writer
        Indented = false,
    };

    /// <summary>UTF-8 JSON with the keys sorted, as the macOS app writes it.</summary>
    public byte[] ToJsonUtf8()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("accessKeyId", AccessKeyId);
            w.WriteString("bucket", Bucket);
            w.WriteString("endpoint", Endpoint);
            w.WriteString("name", Name);
            w.WriteBoolean("pathStyle", PathStyle);
            w.WriteString("prefix", VaultPrefix);
            w.WriteString("region", Region);
            w.WriteString("secretAccessKey", SecretAccessKey);
            w.WriteNumber("v", Version);
            w.WriteString("vaultPassword", VaultPassword);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public string Encode() => Prefix + Base64UrlEncode(ToJsonUtf8());

    public static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Accepts padded or unpadded base64url; also tolerates standard base64 (+ /). Null when invalid.</summary>
    public static byte[]? Base64UrlDecode(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        var pad = t.IndexOf('=');
        if (pad >= 0)
        {
            // Padding only at the end, and only up to the full 4-character group.
            if (t.TrimEnd('=').Contains('=') || t.Length % 4 != 0) return null;
        }
        if (t.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))) return null;
        var rem = t.TrimEnd('=').Length % 4;
        if (rem == 1) return null;
        t = t.TrimEnd('=');
        if (rem > 0) t += new string('=', 4 - rem);
        try { return Convert.FromBase64String(t); }
        catch (FormatException) { return null; }
    }

    // ---- decode --------------------------------------------------------------------------

    public static bool LooksLikeSharePayload(string? s) =>
        (s ?? "").Trim().StartsWith(Scheme, StringComparison.Ordinal);

    /// <summary>
    /// Parses a share string. Surrounding whitespace is ignored. Unknown JSON keys are ignored; a missing
    /// prefix, region or pathStyle falls back to "", "us-east-1" and true.
    /// </summary>
    public static VaultSharePayload Decode(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) throw new ShareFormatException("Paste a CryptoMako share string first.");
        if (!s.StartsWith(Scheme, StringComparison.Ordinal))
            throw new ShareFormatException($"This isn't a CryptoMako share string (it should start with {Prefix}).");
        if (!s.StartsWith(Prefix, StringComparison.Ordinal))
        {
            var rest = s[Scheme.Length..];
            var digits = new string(rest.TakeWhile(char.IsAsciiDigit).ToArray());
            throw new ShareFormatException($"This share string uses version {(digits.Length == 0 ? "?" : digits)}, which this version of CryptoMako can't read. Update CryptoMako.");
        }
        var body = s[Prefix.Length..];
        if (body.Length == 0 || Base64UrlDecode(body) is not { } data)
            throw new ShareFormatException("The share string is damaged (invalid encoding). Copy it again from the other device.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(data); }
        catch (JsonException) { throw new ShareFormatException("The share string is damaged (invalid contents). Copy it again from the other device."); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ShareFormatException("The share string is damaged (invalid contents).");

            if (root.TryGetProperty("v", out var v) && v.ValueKind != JsonValueKind.Null)
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n))
                    throw new ShareFormatException("The share string is damaged (invalid contents).");
                if (n != Version)
                    throw new ShareFormatException($"This share string uses version {n}, which this version of CryptoMako can't read. Update CryptoMako.");
            }

            string? Str(string key)
            {
                if (!root.TryGetProperty(key, out var e) || e.ValueKind == JsonValueKind.Null) return null;
                if (e.ValueKind != JsonValueKind.String)
                    throw new ShareFormatException("The share string is damaged (invalid contents).");
                return e.GetString();
            }

            var name = Str("name");
            if (string.IsNullOrWhiteSpace(name)) throw new ShareFormatException("The share string has no vault name.");
            var endpoint = Str("endpoint");
            if (string.IsNullOrEmpty(endpoint)) throw new ShareFormatException("The share string has no endpoint.");
            var bucket = Str("bucket");
            if (string.IsNullOrEmpty(bucket)) throw new ShareFormatException("The share string has no bucket.");

            var pathStyle = DefaultPathStyle;
            if (root.TryGetProperty("pathStyle", out var ps) && ps.ValueKind != JsonValueKind.Null)
            {
                if (ps.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ShareFormatException("The share string is damaged (invalid contents).");
                pathStyle = ps.GetBoolean();
            }
            var region = Str("region");

            return new VaultSharePayload
            {
                Name = name!,
                Endpoint = endpoint!,
                Region = string.IsNullOrEmpty(region) ? DefaultRegion : region!,
                Bucket = bucket!,
                VaultPrefix = Str("prefix") ?? "",
                PathStyle = pathStyle,
                AccessKeyId = Str("accessKeyId") ?? "",
                SecretAccessKey = Str("secretAccessKey") ?? "",
                VaultPassword = Str("vaultPassword") ?? "",
            };
        }
    }

    // ---- profiles ------------------------------------------------------------------------

    /// <summary>The share payload for a saved vault and its secrets (empty strings when a secret isn't saved).</summary>
    public static VaultSharePayload ForProfile(VaultProfile profile, VaultSettings settings, string? secretAccessKey, string? vaultPassword) => new()
    {
        Name = profile.Name,
        Endpoint = settings.Endpoint,
        Region = string.IsNullOrEmpty(settings.Region) ? DefaultRegion : settings.Region,
        Bucket = settings.Bucket,
        VaultPrefix = settings.Prefix,
        PathStyle = settings.PathStyle,
        AccessKeyId = settings.AccessKey,
        SecretAccessKey = secretAccessKey ?? "",
        VaultPassword = vaultPassword ?? "",
    };

    /// <summary>Connection settings of an imported vault (same keys Add Vault writes).</summary>
    public VaultSettings ToSettings() => new()
    {
        StorageMode = "s3",
        Endpoint = Endpoint.Trim(),
        Region = string.IsNullOrWhiteSpace(Region) ? DefaultRegion : Region.Trim(),
        Bucket = Bucket.Trim(),
        Prefix = VaultPrefix.Trim(),
        AccessKey = AccessKeyId.Trim(),
        PathStyle = PathStyle,
    };

    public override string ToString() => $"VaultSharePayload({Name})"; // never print secrets
}
