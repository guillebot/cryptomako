namespace CryptoMako.App;

public static class AppPaths
{
    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako");

    public static string SettingsPath => Path.Combine(ConfigDir, "settings.json");
    /// <summary>Vault profiles (same model as macOS / Linux); vault #1 is migrated from settings.json.</summary>
    public static string VaultsPath => Path.Combine(ConfigDir, "vaults.json");
    public static string PreferencesPath => Path.Combine(ConfigDir, "app-preferences.json");
    /// <summary>Windows-local backup sources list (not settings.json).</summary>
    public static string BackupSourcesPath => Path.Combine(ConfigDir, "backup-sources.json");
    public static string SyncStatePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako", "backup-sync-state.json");

    /// <summary>Backup index per destination vault: legacy name for vault #1, "-&lt;id&gt;" for others (macOS parity).</summary>
    public static string SyncStatePathFor(CryptoMako.Vault.VaultProfile? profile) =>
        profile is null || profile.UsesLegacyStorage
            ? SyncStatePath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako", profile.StateFileName("backup-sync-state"));

    /// <summary>Explorer sync root per vault: vault #1 keeps SyncRoot; others SyncRoot-&lt;id&gt;.</summary>
    public static string SyncRootPathFor(CryptoMako.Vault.VaultProfile? profile) =>
        profile is null || profile.UsesLegacyStorage
            ? SyncRootPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako", "SyncRoot-" + profile.Id);

    /// <summary>Where unsynced files are moved when "Remove from this PC when locked" removes a sync root.</summary>
    public static string UnsyncedFilesDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CryptoMako unsynced");

    /// <summary>Add Vault draft (non-secret fields only, 1.2.1 parity).</summary>
    public static string AddVaultDraftPath => Path.Combine(ConfigDir, "add-vault-draft.json");

    /// <summary>Default soft CfAPI sync root under LocalAppData (Explorer viewer).</summary>
    public static string SyncRootPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako", "SyncRoot");
}
