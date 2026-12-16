namespace CryptoMako.Vault;

internal static class EncodingUtil
{
    public static byte[] Base64(string s) => Convert.FromBase64String(s);

    public static byte[] Base64Url(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        switch (t.Length % 4)
        {
            case 2: t += "=="; break;
            case 3: t += "="; break;
        }
        return Convert.FromBase64String(t);
    }

    public static string ToBase64Url(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// base64url WITH '=' padding, as the Cryptomator format and macOS/Linux use for encrypted
    /// file names. (ToBase64Url strips padding and stays in use for JWTs.)
    /// </summary>
    public static string ToBase64UrlPadded(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data)
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>True when a base64url ciphertext name carries no '=' padding (written by older Windows builds).</summary>
    public static bool IsUnpaddedBase64Url(string s) => !s.EndsWith('=');
    public static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var result = new byte[a.Length + b.Length];
        a.CopyTo(result);
        b.CopyTo(result.AsSpan(a.Length));
        return result;
    }
}
