namespace CryptoMako.App;

/// <summary>
/// App data locations. Production uses %APPDATA%\CryptoMako and %LOCALAPPDATA%\CryptoMako.
/// Tests (and only tests) redirect them with CRYPTOMAKO_APPDATA_DIR / CRYPTOMAKO_LOCALAPPDATA_DIR.
/// When CRYPTOMAKO_TEST_ISOLATION=1 (set by the test assembly's ModuleInitializer), resolving to the
/// real folders throws, so a test can never read or write Guillermo's real configuration.
/// </summary>
public static class AppPaths
{
    public const string AppDataOverrideEnv = "CRYPTOMAKO_APPDATA_DIR";
    public const string LocalAppDataOverrideEnv = "CRYPTOMAKO_LOCALAPPDATA_DIR";
    public const string TestIsolationEnv = "CRYPTOMAKO_TEST_ISOLATION";

    private static bool IsolationRequired =>
        Environment.GetEnvironmentVariable(TestIsolationEnv) == "1";

    private static string Resolve(string overrideEnv, Environment.SpecialFolder folder)
    {
        var real = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(folder), "CryptoMako"));
        var ov = Environment.GetEnvironmentVariable(overrideEnv);
        if (string.IsNullOrWhiteSpace(ov))
        {
            if (IsolationRequired)
                throw new InvalidOperationException(
                    $"Test isolation: {overrideEnv} is not set; refusing to use the real {real}.");
            return real;
        }
        var full = Path.GetFullPath(ov);
        if (IsolationRequired && IsSameOrInside(full, real))
            throw new InvalidOperationException(
                $"Test isolation: {overrideEnv}={full} resolves to the real {real}.");
        return full;
    }

    private static bool IsSameOrInside(string path, string root)
    {
        var p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(p, r, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static string ConfigDir => Resolve(AppDataOverrideEnv, Environment.SpecialFolder.ApplicationData);

    /// <summary>%LOCALAPPDATA%\CryptoMako (sync state, sync roots), overridable for tests.</summary>
    public static string LocalDataDir => Resolve(LocalAppDataOverrideEnv, Environment.SpecialFolder.LocalApplicationData);

    public static string SettingsPath => Path.Combine(ConfigDir, "settings.json");
    /// <summary>Vault profiles (same model as macOS / Linux); vault #1 is migrated from settings.json.</summary>
    public static string VaultsPath => Path.Combine(ConfigDir, "vaults.json");
    public static string PreferencesPath => Path.Combine(ConfigDir, "app-preferences.json");
    /// <summary>Windows-local backup sources list (not settings.json).</summary>
    public static string BackupSourcesPath => Path.Combine(ConfigDir, "backup-sources.json");
    public static string SyncStatePath => Path.Combine(LocalDataDir, "backup-sync-state.json");

    /// <summary>Backup index per destination vault: legacy name for vault #1, "-&lt;id&gt;" for others (macOS parity).</summary>
    public static string SyncStatePathFor(CryptoMako.Vault.VaultProfile? profile) =>
        profile is null || profile.UsesLegacyStorage
            ? SyncStatePath
            : Path.Combine(LocalDataDir, profile.StateFileName("backup-sync-state"));

    /// <summary>Explorer sync root per vault: vault #1 keeps SyncRoot; others SyncRoot-&lt;id&gt;.</summary>
    public static string SyncRootPathFor(CryptoMako.Vault.VaultProfile? profile) =>
        profile is null || profile.UsesLegacyStorage
            ? SyncRootPath
            : Path.Combine(LocalDataDir, "SyncRoot-" + profile.Id);

    /// <summary>Where unsynced files are moved when "Remove from this PC when locked" removes a sync root.</summary>
    public static string UnsyncedFilesDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CryptoMako unsynced");

    /// <summary>Add Vault draft (non-secret fields only, 1.2.1 parity).</summary>
    public static string AddVaultDraftPath => Path.Combine(ConfigDir, "add-vault-draft.json");

    /// <summary>Default soft CfAPI sync root under LocalAppData (Explorer viewer).</summary>
    public static string SyncRootPath => Path.Combine(LocalDataDir, "SyncRoot");
}
