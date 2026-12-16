using System.Text;
using CryptoMako.Vault;

namespace CryptoMako.App;

/// <summary>
/// "List root" / "List recursive" text, same shape as the macOS app
/// (VaultController.listing): vault header, blank line, then one entry per line,
/// directories with a trailing "/".
/// </summary>
public static class VaultListingFormatter
{
    public const int MaxRecursiveEntries = 2_000;

    public static string Format(VaultMetadata metadata, IReadOnlyList<string> entries, bool recursive, bool truncated = false)
    {
        var sb = new StringBuilder();
        sb.Append("format=").Append(metadata.Format).Append('\n');
        sb.Append("combo=").Append(metadata.CipherCombo).Append('\n');
        sb.Append("jti=").Append(string.IsNullOrEmpty(metadata.Jti) ? "none" : metadata.Jti).Append('\n');
        sb.Append('\n');
        foreach (var e in entries)
        {
            var line = e;
            if (recursive && line.StartsWith('/'))
                line = line[1..];
            sb.Append(line).Append('\n');
        }
        if (truncated)
            sb.Append("… truncated at ").Append(MaxRecursiveEntries).Append(" entries\n");
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>macOS detail text: "Listed root — N vault entries." / "Listed recursively — N vault entries."</summary>
    public static string Summary(bool recursive, int entries) =>
        (recursive ? "Listed recursively — " : "Listed root — ") + entries + " vault entries.";
}
