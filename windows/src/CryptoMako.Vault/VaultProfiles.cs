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

    /// <summary>Whole-second UTC ("2026-12-15T21:10:00Z"), the form macOS writes.</summary>
    [JsonPropertyName("addedAt")]
    [JsonConverter(typeof(WholeSecondUtcConverter))]
    public DateTimeOffset AddedAt { get; set; } = WholeSecondUtcConverter.Truncate(DateTimeOffset.UtcNow);

    /// <summary>Keys written by other platforms that this version does not model (e.g. macOS "finderName"); kept on save.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraKeys { get; set; }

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

    /// <summary>Top-level keys this version does not model; kept on save.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraKeys { get; set; }

    /// <summary>
    /// Set when vaults.json could not be read. This store is then read-only: Save refuses, so a
    /// damaged file is never replaced by an empty or migrated one.
    /// </summary>
    [JsonIgnore]
    public string? LoadError { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Loads vaults.json, or creates it with the single-vault settings.json as
    /// vault #1 ("CryptoMako"). Idempotent; never modifies settings.json. An
    /// unreadable vaults.json is left untouched and <see cref="VaultProfilesFormatException"/> is thrown.
    /// </summary>
    public static VaultProfilesStore LoadOrMigrate(string storePath, string? legacySettingsPath)
    {
        if (File.Exists(storePath))
        {
            VaultProfilesStore? loaded = null;
            string? problem = null;
            try
            {
                loaded = JsonSerializer.Deserialize<VaultProfilesStore>(File.ReadAllText(storePath), Json);
                if (loaded is null) problem = "the file is empty or contains only null";
            }
            catch (JsonException ex) { problem = ex.Message; }
            catch (NotSupportedException ex) { problem = ex.Message; }
            if (problem is not null)
            {
                // Never move, rewrite or silently replace a vaults.json that cannot be read.
                throw new VaultProfilesFormatException(storePath, problem);
            }
            loaded!.Profiles ??= new();
            loaded.Profiles.RemoveAll(p => p is null);
            foreach (var p in loaded.Profiles)
            {
                p.Settings ??= new();
                if (string.IsNullOrWhiteSpace(p.Id)) p.Id = Guid.NewGuid().ToString().ToUpperInvariant();
                p.Name ??= "";
            }
            return loaded;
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

    /// <summary>
    /// Settings to connect with. vaults.json is the source of truth for every vault, vault #1
    /// (usesLegacyStorage) included. settings.json is only a fallback for a vault #1 whose
    /// vaults.json entry has no connection values yet (written by an older build, which saved
    /// vault #1 to settings.json only).
    /// </summary>
    public static VaultSettings SettingsFor(VaultProfile profile, string? legacySettingsPath)
    {
        if (profile.UsesLegacyStorage && !HasConnectionValues(profile.Settings)
            && !string.IsNullOrEmpty(legacySettingsPath) && TryLegacy(legacySettingsPath, out var live))
            return live;
        return profile.Settings;
    }

    private static bool HasConnectionValues(VaultSettings s) =>
        !string.IsNullOrWhiteSpace(s.Endpoint) || !string.IsNullOrWhiteSpace(s.Bucket)
        || !string.IsNullOrWhiteSpace(s.AccessKey) || !string.IsNullOrWhiteSpace(s.LocalVaultPath);

    /// <summary>
    /// Vault #1 saved by older builds lives in settings.json, and its copy inside vaults.json can be
    /// stale (monster: vaults.json accessKey "" while settings.json had the key). Copies the live
    /// settings.json values into that vault's vaults.json entry, in memory. Returns true when
    /// something changed, so the caller can save vaults.json. Never modifies settings.json.
    /// </summary>
    public static bool AdoptLegacySettings(VaultProfilesStore store, string? legacySettingsPath)
    {
        if (store.LoadError is not null) return false;
        if (string.IsNullOrEmpty(legacySettingsPath) || !TryLegacy(legacySettingsPath, out var live)) return false;
        var changed = false;
        foreach (var p in store.Profiles.Where(p => p.UsesLegacyStorage))
        {
            // settings.json without an access key never blanks one already in vaults.json.
            if (string.IsNullOrWhiteSpace(live.AccessKey) && !string.IsNullOrWhiteSpace(p.Settings.AccessKey)) continue;
            var adopted = live.Clone();
            adopted.NormalizeForSave();
            var current = p.Settings.Clone();
            current.NormalizeForSave();
            if (adopted.Serialize() == current.Serialize()) continue;
            // Keep keys of other platforms that vaults.json already carries.
            adopted.ExtraKeys ??= p.Settings.ExtraKeys;
            p.Settings = adopted;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Loads like <see cref="LoadOrMigrate"/>, but on a vaults.json parse failure returns an empty,
    /// read-only store whose <see cref="LoadError"/> carries the message (for the UI).
    /// </summary>
    public static VaultProfilesStore LoadOrReport(string storePath, string? legacySettingsPath)
    {
        try { return LoadOrMigrate(storePath, legacySettingsPath); }
        catch (VaultProfilesFormatException ex)
        {
            return new VaultProfilesStore { LoadError = ex.Message };
        }
    }

    /// <summary>Atomic write (temp file + replace). Refuses when the file could not be read.</summary>
    public void Save(string path)
    {
        if (LoadError is not null)
            throw new VaultProfilesFormatException(path, "not saving over a vaults.json that could not be read. " + LoadError);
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
    /// <summary>
    /// Persistent account: <c>ACCOUNT.&lt;id&gt;</c> for every vault, like the macOS Keychain.
    /// Vault #1 (usesLegacyStorage) used the unsuffixed account; that stays as a read fallback
    /// and is copied to the per-vault account by <see cref="MigrateLegacySecrets"/>.
    /// Before any vault exists (profile null) the unsuffixed account is used.
    /// </summary>
    public static string Account(string baseAccount, VaultProfile? profile) =>
        profile is null ? baseAccount : $"{baseAccount}.{profile.Id}";

    /// <summary>The unsuffixed account vault #1 used before per-vault accounts.</summary>
    public static string LegacyAccount(string baseAccount) => baseAccount;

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
        if (profile is { UsesLegacyStorage: true })
        {
            // Not migrated yet: vault #1's secret is still under the unsuffixed account.
            var legacy = store.GetSecret(LegacyAccount(baseAccount));
            if (!string.IsNullOrEmpty(legacy)) return legacy;
        }
        var env = Environment.GetEnvironmentVariable(baseAccount);
        return string.IsNullOrEmpty(env) ? null : env;
    }

    /// <summary>
    /// Saves to the vault's own account. For vault #1 the unsuffixed account is kept in sync, so an
    /// older build (which reads only that one) still sees the current secret.
    /// </summary>
    public static void Set(ISecretStore store, string baseAccount, VaultProfile? profile, string value)
    {
        store.SetSecret(Account(baseAccount, profile), value);
        if (profile is { UsesLegacyStorage: true })
            store.SetSecret(LegacyAccount(baseAccount), value);
    }

    /// <summary>
    /// One-time migration: copies vault #1's secrets from the unsuffixed accounts
    /// (CRYPTOMAKO_SECRET_KEY, CRYPTOMAKO_PASSWORD) to its per-vault accounts
    /// (CRYPTOMAKO_SECRET_KEY.&lt;id&gt;, CRYPTOMAKO_PASSWORD.&lt;id&gt;) when the per-vault one is empty.
    /// The old entry is never deleted: it is read first, the copy is written, and the copy is read
    /// back before the migration counts as done. Also moves a draft's secrets (saved before vault #1
    /// existed) into vault #1. Returns the accounts copied. Never throws on store errors.
    /// </summary>
    public static List<string> MigrateLegacySecrets(ISecretStore store, VaultProfilesStore vaults)
    {
        var copied = new List<string>();
        if (!store.IsPersistent || vaults.LoadError is not null) return copied;
        foreach (var p in vaults.Profiles.Where(p => p.UsesLegacyStorage))
        {
            foreach (var a in new[] { SecretAccounts.SecretKey, SecretAccounts.Password })
            {
                try
                {
                    var target = Account(a, p);
                    if (!string.IsNullOrEmpty(store.GetStoredSecret(target))) continue;
                    var old = store.GetStoredSecret(LegacyAccount(a));
                    if (string.IsNullOrEmpty(old)) continue;
                    store.SetSecret(target, old);
                    if (store.GetStoredSecret(target) == old) copied.Add(target);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // Keep using the old entry through the read fallback; retry next launch.
                }
            }
        }
        return copied;
    }

    /// <summary>Copies secrets saved under the unsuffixed accounts (draft, before vault #1 existed) to vault #1.</summary>
    public static void AdoptDraftSecrets(ISecretStore store, VaultProfile created)
    {
        if (!store.IsPersistent) return;
        foreach (var a in new[] { SecretAccounts.SecretKey, SecretAccounts.Password })
        {
            try
            {
                var target = Account(a, created);
                if (!string.IsNullOrEmpty(store.GetStoredSecret(target))) continue;
                var old = store.GetStoredSecret(LegacyAccount(a));
                if (!string.IsNullOrEmpty(old)) store.SetSecret(target, old);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        }
    }

    /// <summary>
    /// Forget a removed vault's per-vault secrets. Vault #1's unsuffixed legacy accounts are left
    /// untouched, as before.
    /// </summary>
    public static void DeleteAll(ISecretStore store, VaultProfile profile)
    {
        foreach (var a in new[] { SecretAccounts.Password, SecretAccounts.SecretKey })
            store.DeleteSecret(Account(a, profile));
    }
}

/// <summary>vaults.json exists but cannot be parsed. The file is left as it is.</summary>
public sealed class VaultProfilesFormatException : Exception
{
    public string Path { get; }
    public VaultProfilesFormatException(string path, string problem)
        : base($"Cannot read the vault list {path}: {problem}. The file was left unchanged; fix it or restore a backup, then restart CryptoMako.")
        => Path = path;
}

/// <summary>Reads any ISO-8601 date; writes whole-second UTC, e.g. "2026-12-15T21:10:00Z".</summary>
public sealed class WholeSecondUtcConverter : JsonConverter<DateTimeOffset>
{
    public static DateTimeOffset Truncate(DateTimeOffset v)
    {
        var u = v.ToUniversalTime();
        return new DateTimeOffset(u.Year, u.Month, u.Day, u.Hour, u.Minute, u.Second, TimeSpan.Zero);
    }

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return Truncate(DateTimeOffset.UtcNow);
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var v))
                return v.ToUniversalTime();
            if (DateTimeOffset.TryParse(text, out v)) return v.ToUniversalTime();
        }
        throw new JsonException("addedAt is not a date");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Truncate(value).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
}
