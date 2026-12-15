using System.Text;
using System.Text.RegularExpressions;

namespace CryptoMako.Vault;

/// <summary>
/// Non-blocking form warnings for the S3 connection fields (Vault tab and Add Vault).
/// Guillermo ended up with "vault" in two boxes because one label covered two inputs.
/// </summary>
public static partial class S3FieldChecks
{
    public const string PrefixLooksLikeAccessKeyMessage =
        "This looks like an access key ID. It probably belongs in Access key ID; Folder in bucket is usually empty.";

    public const string AccessKeyIsBucketMessage =
        "This is the same as the bucket name. Did you mean to put your access key ID here?";

    [GeneratedRegex("^[A-Z0-9]{16,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccessKeyIdShape();

    /// <summary>True when the prefix is 16-32 uppercase letters/digits, the shape of an S3 access key ID.</summary>
    public static bool PrefixLooksLikeAccessKeyId(string? prefix)
    {
        var p = (prefix ?? "").Trim().Trim('/');
        return AccessKeyIdShape().IsMatch(p);
    }

    /// <summary>Warning text for the prefix box, or null.</summary>
    public static string? PrefixWarning(string? prefix) =>
        PrefixLooksLikeAccessKeyId(prefix) ? PrefixLooksLikeAccessKeyMessage : null;

    /// <summary>Warning text for the access key ID box when it equals the bucket name, or null.</summary>
    public static string? AccessKeyWarning(string? accessKey, string? bucket)
    {
        var a = (accessKey ?? "").Trim();
        var b = (bucket ?? "").Trim();
        if (a.Length == 0 || b.Length == 0) return null;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ? AccessKeyIsBucketMessage : null;
    }
}

/// <summary>Detects responses that are a web page or a redirect instead of S3 (e.g. the TrueNAS web UI on port 443).</summary>
public static class S3ResponseCheck
{
    public const string WebPageMessage =
        "The endpoint returned a web page, not S3. Check the address and port (for example TrueNAS S3 uses :9000).";

    public static bool IsRedirect(int status) => status is >= 300 and <= 399;

    public static bool IsHtmlContentType(string? contentType) =>
        !string.IsNullOrWhiteSpace(contentType)
        && (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("application/xhtml", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the body starts with &lt;!doctype or &lt;html (after a BOM and whitespace).</summary>
    public static bool LooksLikeHtmlBody(ReadOnlySpan<byte> body)
    {
        if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
            body = body[3..];
        var head = Encoding.UTF8.GetString(body[..Math.Min(body.Length, 256)]).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return head.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWebPage(int status, string? contentType, ReadOnlySpan<byte> body) =>
        IsRedirect(status) || IsHtmlContentType(contentType) || LooksLikeHtmlBody(body);
}

/// <summary>The endpoint answered with a web page or a redirect instead of S3.</summary>
public sealed class S3WebPageException : ObjectStoreException
{
    public int Status { get; }
    public S3WebPageException(int status) : base(S3ResponseCheck.WebPageMessage) => Status = status;
}
