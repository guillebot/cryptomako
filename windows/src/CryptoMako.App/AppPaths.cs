namespace CryptoMako.App;

/// <summary>
/// App data locations. Production uses %APPDATA%\CryptoMako and %LOCALAPPDATA%\CryptoMako.
/// Tests (and only tests) redirect them with CRYPTOMAKO_APPDATA_DIR / CRYPTOMAKO_LOCALAPPDATA_DIR.
/// The overrides are honored only when CRYPTOMAKO_TEST_ISOLATION=1 is set AND the process is a test
/// host (testhost / xunit). The Desktop app and CLI ignore them otherwise and use the real folders,
/// so an app started from a shell that still has test variables set (for example after a test run)
/// never reads an empty temp configuration. When isolation applies, resolving to the real folders
/// throws, so a test can never read or write Guillermo's real configuration.
/// </summary>
public static class AppPaths
{
    public const string AppDataOverrideEnv = "CRYPTOMAKO_APPDATA_DIR";
    public const string LocalAppDataOverrideEnv = "CRYPTOMAKO_LOCALAPPDATA_DIR";
    public const string TestIsolationEnv = "CRYPTOMAKO_TEST_ISOLATION";

    private static readonly Lazy<bool> TestHost = new(DetectTestHost);
    private static int _warnedIgnoredOverride;

    /// <summary>True when this process is a test host (testhost.exe, xunit console runner, or an entry assembly of a test framework).</summary>
    public static bool IsTestHostProcess => TestHost.Value;

    /// <summary>Overrides apply only in a test host that also set CRYPTOMAKO_TEST_ISOLATION=1.</summary>
    public static bool OverridesHonored =>
        OverridesAllowed(Environment.GetEnvironmentVariable(TestIsolationEnv), IsTestHostProcess);

    /// <summary>Pure decision: isolation flag "1" and a test host process.</summary>
    public static bool OverridesAllowed(string? isolationValue, bool isTestHost) =>
        isolationValue == "1" && isTestHost;

    /// <summary>Pure classification of process/entry assembly names.</summary>
    public static bool LooksLikeTestHost(string? processName, string? entryAssemblyName)
    {
        static bool Match(string? n) =>
            !string.IsNullOrEmpty(n) &&
            (n.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
             || n.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
             || n.StartsWith("ReSharperTestRunner", StringComparison.OrdinalIgnoreCase));
        return Match(processName) || Match(entryAssemblyName);
    }

    private static bool DetectTestHost()
    {
        string? proc = null;
        try { proc = Path.GetFileNameWithoutExtension(Environment.ProcessPath); } catch { /* ignore */ }
        string? entry = null;
        try { entry = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name; } catch { /* ignore */ }
        return LooksLikeTestHost(proc, entry);
    }

    private static bool IsolationRequired => OverridesHonored;

    private static string Resolve(string overrideEnv, Environment.SpecialFolder folder)
    {
        var real = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(folder), "CryptoMako"));
        var ov = Environment.GetEnvironmentVariable(overrideEnv);
        if (!string.IsNullOrWhiteSpace(ov) && !OverridesHonored)
        {
            if (Interlocked.Exchange(ref _warnedIgnoredOverride, 1) == 0)
            {
                var msg = $"CryptoMako: ignoring {AppDataOverrideEnv}/{LocalAppDataOverrideEnv} overrides " +
                          $"(honored only in a test host with {TestIsolationEnv}=1); using the real app data folders.";
                try { Console.Error.WriteLine(msg); } catch { /* ignore */ }
                System.Diagnostics.Trace.WriteLine(msg);
            }
            return real;
        }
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
