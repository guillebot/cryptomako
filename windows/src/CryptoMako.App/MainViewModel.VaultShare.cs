using CryptoMako.Vault;

namespace CryptoMako.App;

/// <summary>What "Share vault…" shows. Secrets are held in memory only while the share window is open.</summary>
public sealed record VaultShareDetails(
    string VaultId,
    string Name,
    string Endpoint,
    string Region,
    string Bucket,
    string Prefix,
    bool PathStyle,
    string AccessKeyId,
    string? SecretAccessKey,
    string? VaultPassword)
{
    public bool HasSecretKey => !string.IsNullOrEmpty(SecretAccessKey);
    public bool HasVaultPassword => !string.IsNullOrEmpty(VaultPassword);

    /// <summary>Payload; <paramref name="typedPassword"/> is used only when no password is saved.</summary>
    public VaultSharePayload ToPayload(string? typedPassword = null) => new()
    {
        Name = Name,
        Endpoint = Endpoint,
        Region = string.IsNullOrEmpty(Region) ? VaultSharePayload.DefaultRegion : Region,
        Bucket = Bucket,
        VaultPrefix = Prefix,
        PathStyle = PathStyle,
        AccessKeyId = AccessKeyId,
        SecretAccessKey = SecretAccessKey ?? "",
        VaultPassword = HasVaultPassword ? VaultPassword! : (typedPassword ?? ""),
    };

    public override string ToString() => $"VaultShareDetails({Name})"; // never print secrets
}

public sealed partial class MainViewModel
{
    /// <summary>
    /// Details for "Share vault…" of one vault. Secrets are read from that vault's own Credential Manager
    /// entries (legacy unsuffixed names for vault #1), not from environment overrides.
    /// Call only after the user passed Windows Hello / the account password.
    /// </summary>
    public VaultShareDetails GetShareDetails(string id)
    {
        var p = Vaults.Find(id);
        var c = ControllerFor(p.Id);
        var settings = c?.Settings ?? VaultProfilesStore.SettingsFor(p, AppPaths.SettingsPath);
        if (settings.IsLocal)
            throw new InvalidOperationException($"\"{p.Name}\" is a local-folder vault. Share vault works for S3 vaults only.");
        string? Stored(string baseAccount)
        {
            // Stored secrets only (no environment overrides). Vault #1 not yet migrated still has its
            // secrets under the unsuffixed legacy account, so fall back to it like VaultSecrets.Get does.
            var v = _secrets.GetStoredSecret(VaultSecrets.Account(baseAccount, p));
            if (string.IsNullOrEmpty(v) && p.UsesLegacyStorage)
                v = _secrets.GetStoredSecret(VaultSecrets.LegacyAccount(baseAccount));
            return string.IsNullOrEmpty(v) ? null : v;
        }
        return new VaultShareDetails(
            p.Id, p.Name, settings.Endpoint, settings.Region, settings.Bucket, settings.Prefix, settings.PathStyle,
            settings.AccessKey, Stored(SecretAccounts.SecretKey), Stored(SecretAccounts.Password));
    }

    /// <summary>Checks an imported vault the way Add Vault checks "Open existing vault". Null = OK, else a plain-language problem.</summary>
    public delegate Task<string?> ImportVaultCheck(VaultSettings settings, string secretKey, string vaultPassword, CancellationToken ct);

    /// <summary>
    /// "Import vault": parses a pasted share string, checks the vault like Add Vault ("Open existing vault":
    /// vault.cryptomator present, password opens it), then saves it as a NEW vault with a new id. A taken name
    /// gets a number ("Name 2"). Secrets go to the new vault's own Credential Manager entries. Nothing is saved
    /// when the string is invalid or the check fails.
    /// </summary>
    public async Task<VaultProfile> ImportVaultAsync(string? text, ImportVaultCheck? check = null, CancellationToken ct = default)
    {
        var payload = VaultSharePayload.Decode(text); // ShareFormatException: plain-language message
        var settings = payload.ToSettings();
        settings.NormalizeForSave();
        if (string.IsNullOrWhiteSpace(settings.AccessKey))
            throw new InvalidOperationException("The share string has no access key ID.");
        if (string.IsNullOrEmpty(payload.SecretAccessKey))
            throw new InvalidOperationException("The share string has no secret access key.");

        var name = ImportName(payload.Name, settings, Vaults.Profiles.Select(p => p.Name));

        var problem = check is not null
            ? await check(settings, payload.SecretAccessKey, payload.VaultPassword, ct)
            : await CheckImportedVaultAsync(settings, payload.SecretAccessKey, payload.VaultPassword, ct);
        if (problem is not null) throw new InvalidOperationException(problem);

        // Re-read names: another vault may have been added while the check ran.
        name = ImportName(payload.Name, settings, Vaults.Profiles.Select(p => p.Name));
        var p = AddVault(name, settings,
            string.IsNullOrEmpty(payload.VaultPassword) ? null : payload.VaultPassword,
            payload.SecretAccessKey);
        AppendLog($"imported vault \"{p.Name}\" from a share string");
        return p;
    }

    private async Task<string?> CheckImportedVaultAsync(VaultSettings settings, string secretKey, string password, CancellationToken ct)
    {
        IObjectStore store;
        try { store = OpenStoreFor(settings, secretKey); }
        catch (Exception ex) { return ex.Message; }
        try
        {
            var (probe, _) = await VaultCreator.ProbeAsync(store, settings.NormalizedPrefix, ct);
            if (probe != VaultCreator.ProbeResult.ExistingVault)
                return probe == VaultCreator.ProbeResult.Empty
                    ? "No vault found at the location in the share string (no vault.cryptomator). Nothing was imported."
                    : "Only part of a vault was found at the location in the share string (vault.cryptomator missing). Nothing was imported.";
            if (!string.IsNullOrEmpty(password))
            {
                var session = await VaultSession.UnlockAsync(store, settings.NormalizedPrefix, password, ct: ct);
                await session.DisposeAsync();
            }
            return null;
        }
        catch (Exception ex)
        {
            return "Couldn't open the vault from the share string: " + S3ErrorExplainer.HumanReadable(ex, settings.Bucket)
                   + " Nothing was imported.";
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Name for an imported vault: the shared name made valid (unsupported characters become "-", trimmed to
    /// 40 characters), then " 2", " 3", … when a vault already uses it (ignoring case and spaces).
    /// </summary>
    public static string ImportName(string? shared, VaultSettings settings, IEnumerable<string> others)
    {
        var list = others.ToList();
        var cleaned = new System.Text.StringBuilder();
        foreach (var rune in VaultProfilesStore.NormalizeName(shared).EnumerateRunes())
        {
            var s = rune.ToString();
            cleaned.Append(VaultProfilesStore.NameProblem(s == "." ? "x" : s, Array.Empty<string>()) is null || s == " " ? s : "-");
        }
        var name = cleaned.ToString().Trim().TrimStart('.').Trim();
        var runes = name.EnumerateRunes().ToArray();
        if (runes.Length > VaultProfilesStore.MaxNameLength)
            name = string.Concat(runes.Take(VaultProfilesStore.MaxNameLength).Select(r => r.ToString())).Trim();
        if (name.Length == 0 || name.Replace(".", "").Length == 0)
            return VaultProfilesStore.SuggestName(settings, list);
        if (VaultProfilesStore.NameProblem(name, list) is null) return name;
        for (var n = 2; ; n++)
        {
            var suffix = " " + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var head = name.EnumerateRunes().ToArray();
            var max = VaultProfilesStore.MaxNameLength - suffix.Length;
            var candidate = (head.Length > max ? string.Concat(head.Take(max).Select(r => r.ToString())) : name).TrimEnd() + suffix;
            if (VaultProfilesStore.NameProblem(candidate, list) is null) return candidate;
        }
    }
}
