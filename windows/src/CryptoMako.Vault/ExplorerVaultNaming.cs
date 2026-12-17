using System.Text.Json;

namespace CryptoMako.Vault;

/// <summary>
/// Explorer navigation-pane label of a vault's sync root (parity with macOS 1.2.12 Finder names).
/// Explorer shows the registered DisplayNameResource as-is and does not add the provider name,
/// so every vault, including vault #1 (the migrated single vault, usesLegacyStorage), gets
/// "CryptoMako - &lt;name&gt;" once.
/// The name part is the macOS "finderName" when set (vaults.json key shared with the Mac), otherwise the
/// vault name. Any leading "CryptoMako - " is stripped first so the prefix is never doubled.
/// Only the display name changes; sync root ids are unaffected.
/// </summary>
public static class ExplorerVaultNaming
{
    public const string Prefix = "CryptoMako - ";
    public const string LegacyLabel = "CryptoMako";
    public const string FinderNameKey = "finderName";

    /// <summary>The macOS custom Finder name stored in the profile's unmodelled keys, or null.</summary>
    public static string? FinderNameOf(VaultProfile? profile)
    {
        if (profile?.ExtraKeys is null) return null;
        if (!profile.ExtraKeys.TryGetValue(FinderNameKey, out var v) || v.ValueKind != JsonValueKind.String) return null;
        return v.GetString();
    }

    /// <summary>Explorer label for a profile. Null profile (before vault #1 exists) is "CryptoMako".</summary>
    public static string LabelFor(VaultProfile? profile) =>
        profile is null ? LegacyLabel : Label(profile.Name, FinderNameOf(profile), profile.UsesLegacyStorage);

    /// <summary>
    /// Pure naming rule. Every vault with a name, vault #1 included, is "CryptoMako - &lt;name&gt;".
    /// Vault #1 falls back to plain "CryptoMako" only when it has no usable name; other vaults
    /// without one are "CryptoMako - Vault".
    /// </summary>
    public static string Label(string? vaultName, string? finderName, bool isLegacyVault)
    {
        var chosen = StoredFinderName(finderName) ?? (vaultName ?? "").Trim();
        var bare = StripPrefix(chosen);
        if (bare.Length == 0) bare = StripPrefix((vaultName ?? "").Trim());
        if (bare.Length == 0 || IsBareAppName(bare))
            return isLegacyVault ? LegacyLabel : Prefix + "Vault";
        return Prefix + bare;
    }

    /// <summary>In-app hint, e.g. Explorer shows this as "CryptoMako - Photos".</summary>
    public static string Hint(string label) => "Explorer shows this as \u201C" + label + "\u201D.";

    /// <summary>Hint for a vault being added (added vaults are never vault #1).</summary>
    public static string HintForNewVault(string? typedName, string? bucketOrFolderFallback) =>
        Hint(Label(string.IsNullOrWhiteSpace(typedName) ? bucketOrFolderFallback : typedName, null, false));

    /// <summary>macOS storedFinderName: empty/blank or a bare "CryptoMako" means "use the default".</summary>
    private static string? StoredFinderName(string? raw)
    {
        var n = (raw ?? "").Trim();
        if (n.Length == 0 || IsBareAppName(n)) return null;
        return n;
    }

    private static bool IsBareAppName(string name) =>
        string.Equals(name.Replace(" ", ""), LegacyLabel, StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes every leading "CryptoMako - " / "CryptoMako-" (case-insensitive).</summary>
    public static string StripPrefix(string? name)
    {
        var s = (name ?? "").Trim();
        while (true)
        {
            if (s.Equals("CryptoMako -", StringComparison.OrdinalIgnoreCase))
                s = "";
            else if (s.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                s = s[Prefix.Length..].Trim();
            else if (s.StartsWith("CryptoMako-", StringComparison.OrdinalIgnoreCase))
                s = s["CryptoMako-".Length..].Trim();
            else
                return s;
        }
    }
}
