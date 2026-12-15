using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CryptoMako.Vault;

/// <summary>
/// One configured vault (same JSON shape as the macOS app's vaults.json and the
/// Linux CLI). Secrets never live here: they are stored per vault under
/// <c>ACCOUNT.&lt;id&gt;</c> (vault #1 migrated from settings.json keeps the
/// unsuffixed accounts so nobody has to re-enter credentials).
/// </summary>
public sealed class VaultProfile
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString().ToUpperInvariant();

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("settings")]
    public VaultSettings Settings { get; set; } = new();

    [JsonPropertyName("domainIdentifier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DomainIdentifier { get; set; }

    /// <summary>True for vault #1 migrated from the single-vault settings.json.</summary>
    [JsonPropertyName("usesLegacyStorage")]
    public bool UsesLegacyStorage { get; set; }

    [JsonPropertyName("addedAt")]
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// "Remove from this PC when locked" (same key as macOS 1.2.3 "Remove from Mac when locked",
    /// off by default; older vaults.json reads as off). Lock removes this vault's Explorer location
    /// and the downloaded cleartext copies instead of only disconnecting it.
    /// </summary>
    [JsonPropertyName("removeFromMacWhenLocked")]
    public bool RemoveFromMacWhenLocked { get; set; }

    /// <summary>Cloud Files account name: "default" for the migrated vault #1 (keeps its sync root), else the id.</summary>
    [JsonIgnore]
    public string SyncRootAccount => UsesLegacyStorage ? "default" : Id;

    /// <summary>Per-vault state file name: legacy names for vault #1, "-&lt;id&gt;" suffix otherwise (macOS VaultStateFiles).</summary>
    public string StateFileName(string baseName) => UsesLegacyStorage ? baseName + ".json" : $"{baseName}-{Id}.json";
}

/// <summary>vaults.json: the list of vaults and which one is mounted by default.</summary>
public sealed class VaultProfilesStore
{
    public const int MaxNameLength = 40;
    public const string LegacyVaultName = "CryptoMako";

    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("profiles")]
    public List<VaultProfile> Profiles { get; set; } = new();

    [JsonPropertyName("syncVolumeVaultID")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SyncVolumeVaultId { get; set; }

    [JsonPropertyName("defaultVaultID")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultVaultId { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Loads vaults.json, or creates it with the single-vault settings.json as
    /// vault #1 ("CryptoMako"). Idempotent; never modifies settings.json. An
    /// unreadable vaults.json is moved aside, never deleted.
    /// </summary>
    public static VaultProfilesStore LoadOrMigrate(string storePath, string? legacySettingsPath)
    {
        if (File.Exists(storePath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<VaultProfilesStore>(File.ReadAllText(storePath), Json);
                if (loaded is not null)
                {
                    loaded.Profiles ??= new();
                    foreach (var p in loaded.Profiles) p.Settings ??= new();
                    return loaded;
                }
            }
            catch (JsonException) { }
            var aside = $"{storePath}.unreadable-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            File.Move(storePath, aside);
        }

        var store = new VaultProfilesStore();
        if (!string.IsNullOrEmpty(legacySettingsPath) && TryLegacy(legacySettingsPath, out var legacy))
        {
            store.Profiles.Add(new VaultProfile
            {
                Name = LegacyVaultName,
                Settings = legacy,
                UsesLegacyStorage = true,
            });
            store.Save(storePath);
        }
        return store;
    }

    private static bool TryLegacy(string path, out VaultSettings settings)
    {
        settings = new VaultSettings();
        if (!File.Exists(path)) return false;
        try { settings = VaultSettings.LoadFromFile(path); }
        catch (Exception ex) when (ex is JsonException or IOException) { return false; }
        return !string.IsNullOrWhiteSpace(settings.Endpoint) || !string.IsNullOrWhiteSpace(settings.Bucket)
            || !string.IsNullOrWhiteSpace(settings.AccessKey) || !string.IsNullOrWhiteSpace(settings.LocalVaultPath);
    }

    /// <summary>Settings to connect with; vault #1 follows settings.json live.</summary>
    public static VaultSettings SettingsFor(VaultProfile profile, string? legacySettingsPath)
    {
        if (profile.UsesLegacyStorage && !string.IsNullOrEmpty(legacySettingsPath) && TryLegacy(legacySettingsPath, out var live))
            return live;
        return profile.Settings;
    }

    /// <summary>Atomic write (temp file + replace).</summary>
    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        foreach (var p in Profiles) p.Settings.NormalizeForSave();
        var tmp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(tmp, options))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            writer.Write(JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }

    // ---- names -----------------------------------------------------------

    public static string NormalizeName(string? raw) => (raw ?? "").Trim().Normalize(NormalizationForm.FormC);

    /// <summary>Names compare like folders: spaces removed, case-insensitive.</summary>
    public static string FolderKey(string name) =>
        NormalizeName(name).Replace(" ", "").ToLowerInvariant();

    private static bool IsAllowed(Rune r)
    {
        if (r.Value is ' ' or '-' or '_' or '.' or '(' or ')') return true;
        return (Rune.IsLetter(r) || Rune.IsDigit(r)) && !Rune.IsControl(r);
    }

    private static int Length(string s) => s.EnumerateRunes().Count();

    /// <summary>Why the name is not allowed, or null. <paramref name="others"/> are every other vault's names.</summary>
    public static string? NameProblem(string? raw, IEnumerable<string> others)
    {
        var name = NormalizeName(raw);
        if (name.Length == 0 || name.Replace(".", "").Length == 0) return "Enter a name.";
        if (Length(name) > MaxNameLength) return $"Use at most {MaxNameLength} characters.";
        if (name.StartsWith('.')) return "The name can't start with a dot.";
        foreach (var r in name.EnumerateRunes())
            if (!IsAllowed(r))
                return $"The name can't contain \"{r}\". Use letters, numbers, spaces, - _ . ( ).";
        var key = FolderKey(name);
        var clash = others.FirstOrDefault(o => FolderKey(o) == key);
        return clash is null ? null : $"\"{clash}\" already uses this name.";
    }

    /// <summary>Default name: the bucket (plus the last prefix folder), valid and unique.</summary>
    public static string SuggestName(VaultSettings s, IEnumerable<string> others)
    {
        string baseName;
        if (s.IsLocal)
            baseName = Path.GetFileName(s.LocalVaultPath.TrimEnd('/', '\\'));
        else
        {
            baseName = s.Bucket;
            var last = s.Prefix.Trim('/').Split('/').Last();
            if (last.Length > 0) baseName = baseName.Length == 0 ? last : baseName + "-" + last;
        }
        var sb = new StringBuilder();
        foreach (var r in NormalizeName(baseName).EnumerateRunes())
            sb.Append(IsAllowed(r) ? r.ToString() : "-");
        var name = sb.ToString().TrimStart('.');
        var runes = name.EnumerateRunes().ToArray();
        if (runes.Length > MaxNameLength) name = string.Concat(runes.Take(MaxNameLength).Select(x => x.ToString()));
        name = name.Trim();
        if (name.Length == 0) name = "Vault";
        return Uniquify(name, others.ToList());
    }

    private static string Uniquify(string name, List<string> others)
    {
        var keys = others.Select(FolderKey).ToHashSet();
        if (!keys.Contains(FolderKey(name))) return name;
        for (var n = 2; ; n++)
        {
            var suffix = " " + n.ToString(CultureInfo.InvariantCulture);
            var runes = name.EnumerateRunes().ToArray();
            var max = MaxNameLength - suffix.Length;
            var head = runes.Length > max ? string.Concat(runes.Take(max).Select(x => x.ToString())) : name;
            var candidate = head + suffix;
            if (!keys.Contains(FolderKey(candidate))) return candidate;
        }
    }

    private IEnumerable<string> NamesExcept(string? id) =>
        Profiles.Where(p => p.Id != id).Select(p => p.Name);

    // ---- operations --------------------------------------------------------

    /// <summary>By id, or by name (case- and space-insensitive).</summary>
    public VaultProfile Find(string query)
    {
        var byId = Profiles.FirstOrDefault(p => p.Id == query);
        if (byId is not null) return byId;
        var key = FolderKey(query);
        var hits = Profiles.Where(p => FolderKey(p.Name) == key).ToList();
        if (hits.Count > 1) throw new InvalidOperationException($"\"{query}\" matches more than one vault; use its id.");
        return hits.FirstOrDefault()
            ?? throw new InvalidOperationException($"No vault named \"{query}\". Run 'cryptomako vaults list'.");
    }

    /// <summary>The vault to mount: the chosen default when it still exists, else the first.</summary>
    [JsonIgnore]
    public VaultProfile? Default =>
        Profiles.FirstOrDefault(p => p.Id == DefaultVaultId) ?? Profiles.FirstOrDefault();

    public VaultProfile Add(string? name, VaultSettings settings)
    {
        var s = settings.Clone();
        if (string.IsNullOrWhiteSpace(s.Region)) s.Region = "us-east-1";
        s.NormalizeForSave();
        var finalName = string.IsNullOrWhiteSpace(name) ? SuggestName(s, NamesExcept(null)) : NormalizeName(name);
        var problem = NameProblem(finalName, NamesExcept(null));
        if (problem is not null) throw new InvalidOperationException(problem);
        var profile = new VaultProfile { Name = finalName, Settings = s };
        Profiles.Add(profile);
        return profile;
    }

    public VaultProfile Remove(string query)
    {
        var p = Find(query);
        Profiles.Remove(p);
        if (DefaultVaultId == p.Id) DefaultVaultId = null;
        if (SyncVolumeVaultId == p.Id) SyncVolumeVaultId = null;
        return p;
    }

    public VaultProfile Rename(string query, string newName)
    {
        var p = Find(query);
        var name = NormalizeName(newName);
        var problem = NameProblem(name, NamesExcept(p.Id));
        if (problem is not null) throw new InvalidOperationException(problem);
        p.Name = name;
        return p;
    }

    public VaultProfile Use(string query)
    {
        var p = Find(query);
        DefaultVaultId = p.Id;
        return p;
    }
}

/// <summary>Per-vault secret accounts and lookup.</summary>
public static class VaultSecrets
{
    /// <summary>Persistent account: unsuffixed for vault #1 (legacy), else <c>ACCOUNT.&lt;id&gt;</c> like the macOS Keychain.</summary>
    public static string Account(string baseAccount, VaultProfile? profile) =>
        profile is null || profile.UsesLegacyStorage ? baseAccount : $"{baseAccount}.{profile.Id}";

    /// <summary>Per-vault env override, e.g. CRYPTOMAKO_PASSWORD_WORK_PHOTOS.</summary>
    public static string EnvName(string baseAccount, VaultProfile profile)
    {
        var sb = new StringBuilder(baseAccount).Append('_');
        var lastUnderscore = true;
        foreach (var ch in NormalizeAscii(profile.Name))
        {
            if (char.IsAsciiLetterOrDigit(ch)) { sb.Append(char.ToUpperInvariant(ch)); lastUnderscore = false; }
            else if (!lastUnderscore) { sb.Append('_'); lastUnderscore = true; }
        }
        return sb.ToString().TrimEnd('_');
    }

    private static string NormalizeAscii(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString();
    }

    /// <summary>
    /// Lookup order: per-vault env, persistent per-vault account (env with the same
    /// name included for legacy), then the unsuffixed env var as a CI fallback.
    /// </summary>
    public static string? Get(ISecretStore store, string baseAccount, VaultProfile? profile)
    {
        if (profile is not null)
        {
            var perVaultEnv = Environment.GetEnvironmentVariable(EnvName(baseAccount, profile));
            if (!string.IsNullOrEmpty(perVaultEnv)) return perVaultEnv;
        }
        var stored = store.GetSecret(Account(baseAccount, profile));
        if (!string.IsNullOrEmpty(stored)) return stored;
        var env = Environment.GetEnvironmentVariable(baseAccount);
        return string.IsNullOrEmpty(env) ? null : env;
    }

    public static void Set(ISecretStore store, string baseAccount, VaultProfile? profile, string value) =>
        store.SetSecret(Account(baseAccount, profile), value);

    /// <summary>Forget a removed vault's secrets (never touches vault #1's legacy accounts).</summary>
    public static void DeleteAll(ISecretStore store, VaultProfile profile)
    {
        if (profile.UsesLegacyStorage) return;
        foreach (var a in new[] { SecretAccounts.Password, SecretAccounts.SecretKey })
            store.DeleteSecret(Account(a, profile));
    }
}
