using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Runtime.CompilerServices;
using CryptoMako.S3;
using CryptoMako.Vault;

namespace CryptoMako.App;

/// <summary>Shared host ViewModel: Vault / Backup / Settings parity with macOS tabs.</summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    public enum Tab { Vault, Backup, Settings }

    private readonly ISecretStore _secrets;
    private VaultSession? _session;
    private string _status = "locked";
    private string _log = "";
    private Tab _selectedTab = Tab.Vault;
    private string _password = "";
    private string _backupSource = "";
    private string _vaultFolder = Environment.MachineName;
    private bool _busy;
    private S3ProbeResult? _probe;
    private CancellationTokenSource? _monitorCts;
    private CancellationTokenSource? _backupSyncCts;
    private bool _userWantsUnlocked;
    private bool? _lastReachable;
    private IExplorerViewer? _explorerViewer;
    private string? _vaultMetadataFingerprint;
    private bool _remoteChanged;
    private string _backupSourcesSummary = "(none)";
    private string _backupOverlapWarning = "";
    private double _backupProgressPercent;
    private int _backupFilesDone;
    private int _backupFilesTotal;
    private long _backupBytesDone;
    private long _backupBytesTotal;
    private double _backupBytesPerSecond;
    private string _backupCurrentPath = "";
    private string _backupPhase = "";
    private string _backupProgressLabel = "";
    private string _backupSpeedLabel = "";
    private string _backupEtaLabel = "";
    private string _backupCurrentSourceName = "";

    public MainViewModel(ISecretStore? secrets = null)
    {
        _secrets = secrets ?? CompositeSecretStore.Default;
        Vaults = LoadVaultsSafe();
        Settings = ActiveVault is { } active
            ? VaultProfilesStore.SettingsFor(active, AppPaths.SettingsPath).Clone()
            : File.Exists(AppPaths.SettingsPath)
                ? VaultSettings.LoadFromFile(AppPaths.SettingsPath)
                : new VaultSettings();
        Preferences = File.Exists(AppPaths.PreferencesPath)
            ? AppPreferences.Deserialize(File.ReadAllText(AppPaths.PreferencesPath))
            : new AppPreferences();
        BackupSources = File.Exists(AppPaths.BackupSourcesPath)
            ? BackupSourcesStore.LoadFromFile(AppPaths.BackupSourcesPath)
            : new BackupSourcesStore();
        // Soft-migrate vaultFolderName so host-only folders (e.g. MONSTER) gain a
        // source prefix (MONSTER/Users/guill). Old vault objects under the bare host
        // folder are left in place; new syncs write under the prefixed path.
        if (global::CryptoMako.Vault.BackupSource.EnsureSourcePrefixedVaultFolders(BackupSources.Sources))
            BackupSources.SaveToFile(AppPaths.BackupSourcesPath);
        RefreshBackupSourcesSummary();
        // Do not preload passphrase into the bindable Password field (crash-dump / UI lifetime).
        // UnlockAsync / auto-reconnect read CRYPTOMAKO_PASSWORD from the secret store when empty.
    }

    public VaultSettings Settings { get; private set; }

    // ---- vault profiles (multi-vault) -------------------------------------

    /// <summary>All configured vaults (vaults.json). Vault #1 is the migrated settings.json.</summary>
    public VaultProfilesStore Vaults { get; private set; }

    /// <summary>The vault this window unlocks / mounts (the default vault).</summary>
    public VaultProfile? ActiveVault => Vaults.Default;

    public IReadOnlyList<VaultProfile> VaultProfiles => Vaults.Profiles;

    public string ActiveVaultName => ActiveVault?.Name ?? "";

    private static VaultProfilesStore LoadVaultsSafe()
    {
        try { return VaultProfilesStore.LoadOrMigrate(AppPaths.VaultsPath, AppPaths.SettingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new VaultProfilesStore(); }
    }

    private string? VaultSecret(string baseAccount) => VaultSecrets.Get(_secrets, baseAccount, ActiveVault);

    private void RaiseVaultsChanged()
    {
        OnPropertyChanged(nameof(Vaults));
        OnPropertyChanged(nameof(VaultProfiles));
        OnPropertyChanged(nameof(ActiveVault));
        OnPropertyChanged(nameof(ActiveVaultName));
        OnPropertyChanged(nameof(Settings));
    }

    /// <summary>Choose which vault to unlock / mount. Locks the current vault first.</summary>
    public async Task SelectVaultAsync(string idOrName)
    {
        var target = Vaults.Find(idOrName);
        if (target.Id == ActiveVault?.Id) return;
        if (IsUnlocked) await LockAsync();
        Vaults.Use(target.Id);
        Vaults.Save(AppPaths.VaultsPath);
        Settings = VaultProfilesStore.SettingsFor(target, AppPaths.SettingsPath).Clone();
        RaiseVaultsChanged();
        AppendLog($"vault: {target.Name}");
    }

    /// <summary>Add a vault (name defaults to the bucket). Secrets are stored per vault.</summary>
    public VaultProfile AddVault(string? name, VaultSettings settings, string? password = null, string? secretKey = null)
    {
        var p = Vaults.Add(name, settings);
        if (Vaults.Profiles.Count == 1) Vaults.DefaultVaultId = p.Id;
        Vaults.Save(AppPaths.VaultsPath);
        if (!string.IsNullOrEmpty(password)) VaultSecrets.Set(_secrets, SecretAccounts.Password, p, password);
        if (!string.IsNullOrEmpty(secretKey)) VaultSecrets.Set(_secrets, SecretAccounts.SecretKey, p, secretKey);
        RaiseVaultsChanged();
        AppendLog($"added vault \"{p.Name}\"");
        return p;
    }

    public void RenameVault(string idOrName, string newName)
    {
        var p = Vaults.Rename(idOrName, newName);
        Vaults.Save(AppPaths.VaultsPath);
        RaiseVaultsChanged();
        AppendLog($"renamed vault → \"{p.Name}\"");
    }

    /// <summary>Remove a vault profile and its stored secrets. Nothing on the storage is deleted.</summary>
    public async Task RemoveVaultAsync(string idOrName)
    {
        var p = Vaults.Find(idOrName);
        var wasActive = p.Id == ActiveVault?.Id;
        if (wasActive && IsUnlocked) await LockAsync();
        Vaults.Remove(p.Id);
        Vaults.Save(AppPaths.VaultsPath);
        VaultSecrets.DeleteAll(_secrets, p);
        if (wasActive && ActiveVault is { } next)
            Settings = VaultProfilesStore.SettingsFor(next, AppPaths.SettingsPath).Clone();
        RaiseVaultsChanged();
        AppendLog($"removed vault \"{p.Name}\" (nothing on the storage was deleted)");
    }
    public AppPreferences Preferences { get; private set; }
    /// <summary>Windows-local list (backup-sources.json); not settings.json.</summary>
    public BackupSourcesStore BackupSources { get; private set; }

    /// <summary>Platforms-locked <c>backupTransferMode</c> (<c>backup</c>|<c>sync</c>). Default backup.</summary>
    public string BackupTransferMode
    {
        get => AppPreferences.NormalizeBackupTransferMode(Preferences.BackupTransferMode);
        set
        {
            var n = AppPreferences.NormalizeBackupTransferMode(value);
            if (BackupTransferMode == n) return;
            Preferences.BackupTransferMode = n;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSyncTransferMode));
            OnPropertyChanged(nameof(TransferRunAllLabel));
            OnPropertyChanged(nameof(TransferRunVerb));
            OnPropertyChanged(nameof(TransferModeHelp));
        }
    }

    public bool IsSyncTransferMode => Preferences.IsSyncTransferMode;

    public string TransferRunAllLabel => IsSyncTransferMode ? "Sync all" : "Backup all";

    /// <summary>Per-source button label (macOS <c>runVerb</c> parity).</summary>
    public string TransferRunVerb => IsSyncTransferMode ? "Sync" : "Backup";

    public string TransferModeHelp => IsSyncTransferMode
        ? "Sync copies and updates, then deletes ciphertext in the vault under each source's Backups/<folder>/ that is missing from the local tree. It never deletes the local source. Prefer Backup unless you intentionally want vault orphans removed."
        : "Backup copies and updates into the vault. It never deletes the local source, and it does not remove vault files that are missing locally.";

    public string BackupSourcesSummary
    {
        get => _backupSourcesSummary;
        private set { if (_backupSourcesSummary != value) { _backupSourcesSummary = value; OnPropertyChanged(); } }
    }

    /// <summary>Visible Backup-tab banner when nested/overlapping sources are present (soft-warn policy).</summary>
    public string BackupOverlapWarning
    {
        get => _backupOverlapWarning;
        private set { if (_backupOverlapWarning != value) { _backupOverlapWarning = value; OnPropertyChanged(); } }
    }

    public bool HasBackupOverlapWarning => !string.IsNullOrEmpty(BackupOverlapWarning);

    /// <summary>0–100 Backup Sync progress (bytes when known, else files). Cleared when idle.</summary>
    public double BackupProgressPercent
    {
        get => _backupProgressPercent;
        private set { if (Math.Abs(_backupProgressPercent - value) > 0.01) { _backupProgressPercent = value; OnPropertyChanged(); } }
    }

    public int BackupFilesDone
    {
        get => _backupFilesDone;
        private set { if (_backupFilesDone != value) { _backupFilesDone = value; OnPropertyChanged(); } }
    }

    public int BackupFilesTotal
    {
        get => _backupFilesTotal;
        private set { if (_backupFilesTotal != value) { _backupFilesTotal = value; OnPropertyChanged(); } }
    }

    public long BackupBytesDone
    {
        get => _backupBytesDone;
        private set { if (_backupBytesDone != value) { _backupBytesDone = value; OnPropertyChanged(); } }
    }

    public long BackupBytesTotal
    {
        get => _backupBytesTotal;
        private set { if (_backupBytesTotal != value) { _backupBytesTotal = value; OnPropertyChanged(); } }
    }

    public double BackupBytesPerSecond
    {
        get => _backupBytesPerSecond;
        private set { if (Math.Abs(_backupBytesPerSecond - value) > 0.1) { _backupBytesPerSecond = value; OnPropertyChanged(); OnPropertyChanged(nameof(BackupSpeedLabel)); } }
    }

    public string BackupCurrentPath
    {
        get => _backupCurrentPath;
        private set { if (_backupCurrentPath != value) { _backupCurrentPath = value; OnPropertyChanged(); } }
    }

    /// <summary>Vault folder name of the source currently running (empty when idle).</summary>
    public string BackupCurrentSourceName
    {
        get => _backupCurrentSourceName;
        private set { if (_backupCurrentSourceName != value) { _backupCurrentSourceName = value; OnPropertyChanged(); } }
    }

    public string BackupPhase
    {
        get => _backupPhase;
        private set { if (_backupPhase != value) { _backupPhase = value; OnPropertyChanged(); } }
    }

    public string BackupProgressLabel
    {
        get => _backupProgressLabel;
        private set { if (_backupProgressLabel != value) { _backupProgressLabel = value; OnPropertyChanged(); } }
    }

    public string BackupSpeedLabel
    {
        get => _backupSpeedLabel;
        private set { if (_backupSpeedLabel != value) { _backupSpeedLabel = value; OnPropertyChanged(); } }
    }

    public string BackupEtaLabel
    {
        get => _backupEtaLabel;
        private set { if (_backupEtaLabel != value) { _backupEtaLabel = value; OnPropertyChanged(); } }
    }

    public bool IsBackupProgressVisible => IsBackupSyncRunning || BackupProgressPercent > 0 || !string.IsNullOrEmpty(BackupPhase);

    /// <summary>True when vault.cryptomator fingerprint changed since unlock (no merge).</summary>
    public bool RemoteChanged
    {
        get => _remoteChanged;
        private set
        {
            if (_remoteChanged != value)
            {
                _remoteChanged = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RemoteChangeHint));
            }
        }
    }

    public string RemoteChangeHint =>
        RemoteChanged ? "remote changed — remount/refresh" : "";

    public Tab SelectedTab
    {
        get => _selectedTab;
        set { if (_selectedTab != value) { _selectedTab = value; OnPropertyChanged(); } }
    }

    public string Status
    {
        get => _status;
        private set { if (_status != value) { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusTrayLabel)); } }
    }

    public string Log
    {
        get => _log;
        private set { if (_log != value) { _log = value; OnPropertyChanged(); } }
    }

    public string Password
    {
        get => _password;
        set { if (_password != value) { _password = value; OnPropertyChanged(); } }
    }

    public string BackupSource
    {
        get => _backupSource;
        set { if (_backupSource != value) { _backupSource = value; OnPropertyChanged(); } }
    }

    public string VaultFolder
    {
        get => _vaultFolder;
        set { if (_vaultFolder != value) { _vaultFolder = value; OnPropertyChanged(); } }
    }

    public bool Busy
    {
        get => _busy;
        private set { if (_busy != value) { _busy = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusTrayLabel)); } }
    }

    public bool IsUnlocked => _session is not null;

    /// <summary>Live vault session while unlocked; null when locked.</summary>
    public VaultSession? Session => _session;

    public string StatusTrayLabel =>
        Busy ? "busy…" : (IsUnlocked ? "unlocked" : Status);

    /// <summary>Optional soft CfAPI viewer. Bound by Desktop/CLI after a successful sync-root Connect.</summary>
    public IExplorerViewer? ExplorerViewer
    {
        get => _explorerViewer;
        set
        {
            if (!ReferenceEquals(_explorerViewer, value))
            {
                _explorerViewer = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsExplorerViewerConnected));
            }
        }
    }

    /// <summary>True when a bound soft CfAPI viewer reports connected.</summary>
    public bool IsExplorerViewerConnected => _explorerViewer?.IsConnected == true;

    /// <summary>Bind (or clear) the live soft CfAPI provider so Lock can Disconnect it.</summary>
    public void BindExplorerViewer(IExplorerViewer? viewer)
    {
        ExplorerViewer = viewer;
        if (viewer is null)
            AppendLog("CfAPI viewer cleared");
        else if (viewer.IsConnected)
            AppendLog("CfAPI viewer bound (connected)");
        else
            AppendLog("CfAPI viewer bound");
    }

    /// <summary>True while a Backup Sync run is cancellable via Lock.</summary>
    public bool IsBackupSyncRunning =>
        _backupSyncCts is not null && !_backupSyncCts.IsCancellationRequested;

    public string ProbeTrayLabel
    {
        get
        {
            static char L(ProbeLamp lamp) => lamp switch
            {
                ProbeLamp.Ok => 'o',
                ProbeLamp.Fail => 'x',
                ProbeLamp.Skip => '-',
                _ => '?',
            };
            var probe = LastProbe is null
                ? "dns? tcp? https? s3list?"
                : $"dns{L(LastProbe.Dns)} tcp{L(LastProbe.Tcp)} https{L(LastProbe.Https)} s3list{L(LastProbe.List)}";
            var unlocked = IsUnlocked ? "unlocked=o" : "unlocked=?";
            return $"{probe} {unlocked}";
        }
    }

    public S3ProbeResult? LastProbe
    {
        get => _probe;
        private set { _probe = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProbeTrayLabel)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Live limiter for the in-flight Sync (null when idle).</summary>
    private UploadBandwidthLimiter? _liveBandwidthLimiter;

    public void SaveSettings()
    {
        Settings.NormalizeForSave();
        if (ActiveVault is { UsesLegacyStorage: false } active)
        {
            active.Settings = Settings.Clone();
            Vaults.Save(AppPaths.VaultsPath);
        }
        else
        {
            // Vault #1 (or no vault yet) keeps settings.json; a first save migrates it into vault #1.
            Settings.SaveToFile(AppPaths.SettingsPath);
            if (ActiveVault is null)
            {
                Vaults = LoadVaultsSafe();
                RaiseVaultsChanged();
            }
        }
        Preferences.ClampSyncWorkers();
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.PreferencesPath)!);
        File.WriteAllText(AppPaths.PreferencesPath, Preferences.Serialize());
        AppendLog($"saved settings → {AppPaths.SettingsPath}");
        // Bandwidth cap applies live to a running Sync; workers/excludes need the next Sync.
        var live = Volatile.Read(ref _liveBandwidthLimiter);
        if (live is not null)
        {
            live.ApplyPreferences(Preferences);
            AppendLog(live.BytesPerSecond > 0
                ? $"bandwidth cap updated live: {Preferences.SyncUploadCapMbps:0.#} Mbps"
                : "bandwidth cap updated live: unlimited");
        }
    }

    public void SavePasswordToStore()
    {
        if (string.IsNullOrEmpty(Password))
            throw new InvalidOperationException("password empty");
        VaultSecrets.Set(_secrets, SecretAccounts.Password, ActiveVault, Password);
        Password = ""; // drop plaintext from UI binding after persist
        AppendLog($"saved {SecretAccounts.Password} to {(WindowsCredentialStore.IsSupported ? "Credential Manager" : "process env")}");
    }

    public async Task UnlockAsync(CancellationToken ct = default)
    {
        Busy = true;
        try
        {
            await LockAsync(clearWantUnlocked: false);
            var password = string.IsNullOrEmpty(Password)
                ? VaultSecret(SecretAccounts.Password)
                : Password;
            if (string.IsNullOrEmpty(password))
                throw new InvalidOperationException("vault password required");

            if (Settings.IsLocal)
            {
                if (string.IsNullOrWhiteSpace(Settings.LocalVaultPath))
                    throw new InvalidOperationException("localVaultPath required");
                _session = VaultSession.UnlockLocal(Settings.LocalVaultPath, password);
            }
            else
            {
                var secretKey = VaultSecret(SecretAccounts.SecretKey)
                    ?? throw new InvalidOperationException("CRYPTOMAKO_SECRET_KEY required");
                var proxyPass = _secrets.GetSecret(SecretAccounts.ProxyPassword);
                var s3 = S3Settings.From(
                    Settings.Endpoint, Settings.Region, Settings.Bucket,
                    Settings.AccessKey, secretKey, Settings.PathStyle);
                var http = S3ObjectStore.CreateHttpClient(Preferences, proxyPass);
                var store = new S3ObjectStore(s3, http, ownsHttpClient: true);
                _session = await VaultSession.UnlockAsync(store, Settings.NormalizedPrefix, password, ct: ct);
            }

            _userWantsUnlocked = true;
            Password = ""; // passphrase only needed for unlock; store keeps it if saved
            Status = $"unlocked format={_session.Metadata.Format} {_session.RootPath}";
            OnPropertyChanged(nameof(IsUnlocked));
            OnPropertyChanged(nameof(ProbeTrayLabel));
            OnPropertyChanged(nameof(StatusTrayLabel));
            AppendLog(Status);
            await CaptureVaultMetadataFingerprintAsync(ct);
        }
        catch (Exception ex)
        {
            Status = "locked";
            AppendLog("unlock failed: " + ex.Message.Replace('\n', ' '));
            throw;
        }
        finally
        {
            Busy = false;
        }
    }

    public Task LockAsync(bool clearWantUnlocked = true)
    {
        // Platforms Lock High: cancel Backup Sync, then disconnect CfAPI viewer.
        // CredMan / secret-store wipe is deferred - do not call DeleteSecret here.
        CancelBackupSync();
        DisconnectExplorerViewer();

        _session?.Dispose();
        _session = null;
        Password = ""; // drop UI passphrase copy (CredMan wipe is deferred; in-process only)
        _vaultMetadataFingerprint = null;
        RemoteChanged = false;
        if (clearWantUnlocked)
            _userWantsUnlocked = false;
        Status = "locked";
        OnPropertyChanged(nameof(IsUnlocked));
            OnPropertyChanged(nameof(ProbeTrayLabel));
        OnPropertyChanged(nameof(StatusTrayLabel));
        OnPropertyChanged(nameof(IsBackupSyncRunning));
        return Task.CompletedTask;
    }

    /// <summary>Cancel an in-flight Backup Sync (no-op if idle). Does not wipe CredMan.</summary>
    public void CancelBackupSync()
    {
        try { _backupSyncCts?.Cancel(); }
        catch { /* ignore */ }
        OnPropertyChanged(nameof(IsBackupSyncRunning));
        AppendLog("Backup Sync cancel requested");
    }

    /// <summary>Disconnect soft CfAPI viewer if connected, then clear the binding. Does not unregister the sync root.</summary>
    public void DisconnectExplorerViewer()
    {
        var viewer = _explorerViewer;
        if (viewer is null) return;
        try
        {
            if (viewer.IsConnected)
            {
                viewer.Disconnect();
                AppendLog("CfAPI viewer disconnected");
            }
        }
        catch (Exception ex)
        {
            AppendLog("CfAPI disconnect: " + ex.Message.Replace('\n', ' '));
        }
        finally
        {
            // Clear so the next Connect re-binds a live provider (Lock High complete).
            if (ReferenceEquals(_explorerViewer, viewer))
                ExplorerViewer = null;
        }
    }

    /// <summary>
    /// Periodic S3 probe (≈20s). When <see cref="VaultSettings.AutoReconnect"/> is on and the
    /// user previously unlocked (or auto-reconnect was enabled at launch), recover after outages.
    /// </summary>
    public void StartConnectivityMonitor()
    {
        StopConnectivityMonitor();
        var cts = new CancellationTokenSource();
        _monitorCts = cts;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await ProbeEndpointOnceAsync(cts.Token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(20), cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppendLog("connectivity monitor: " + ex.Message.Replace('\n', ' '));
                    try { await Task.Delay(TimeSpan.FromSeconds(20), cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, cts.Token);
    }

    public void StopConnectivityMonitor()
    {
        try { _monitorCts?.Cancel(); } catch { /* ignore */ }
        _monitorCts?.Dispose();
        _monitorCts = null;
    }

    /// <summary>Call when the auto-reconnect checkbox is toggled (persists via SaveSettings).</summary>
    public async Task OnAutoReconnectChangedAsync(CancellationToken ct = default)
    {
        SaveSettings();
        if (Settings.AutoReconnect)
        {
            _userWantsUnlocked = true;
            await AttemptAutoUnlockAsync("preference", ct);
        }
        StartConnectivityMonitor();
    }

    /// <summary>Launch hook: start monitor; if autoReconnect, try unlock once.</summary>
    public async Task InitializeConnectivityAsync(CancellationToken ct = default)
    {
        StartConnectivityMonitor();
        if (Settings.AutoReconnect)
        {
            _userWantsUnlocked = true;
            await AttemptAutoUnlockAsync("launch", ct);
        }
    }

    private int _probeInFlight;

    private async Task ProbeEndpointOnceAsync(CancellationToken ct)
    {
        if (Settings.IsLocal)
        {
            _lastReachable = null;
            return;
        }

        // Debounce overlapping auto-probes (manual ProbeAsync sets Busy separately).
        if (Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0)
            return;
        try
        {
            var secretKey = VaultSecret(SecretAccounts.SecretKey);
            var proxyPass = _secrets.GetSecret(SecretAccounts.ProxyPassword);
            S3ProbeResult result;
            try
            {
                result = await S3Probe.ProbeAsync(Settings, secretKey, Preferences, proxyPass, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new S3ProbeResult
                {
                    Dns = ProbeLamp.Fail,
                    Tcp = ProbeLamp.Fail,
                    Https = ProbeLamp.Fail,
                    List = ProbeLamp.Fail,
                    Detail = ex.Message,
                };
            }

            // Auto probe updates the same lamps as the manual Probe S3 button (macOS parity).
            LastProbe = result;

            // Reachable = TCP ok and HTTPS not failed (list may still fail without credentials).
            var ok = result.Tcp == ProbeLamp.Ok
                     && result.Https is not ProbeLamp.Fail
                     && result.Dns is not ProbeLamp.Fail;

            var previous = _lastReachable;
            _lastReachable = ok;

            if (ok)
            {
                if (previous == false)
                {
                    AppendLog("S3 endpoint reachable again");
                    await AttemptAutoUnlockAsync("reconnect", ct).ConfigureAwait(false);
                }
            }
            else if (previous != false)
            {
                AppendLog("No connectivity to S3 endpoint — check VPN or internet");
            }

            if (IsUnlocked)
                await CheckRemoteChangeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _probeInFlight, 0);
        }
    }

    private async Task AttemptAutoUnlockAsync(string reason, CancellationToken ct)
    {
        // Match macOS: gate on shared VaultSettings.autoReconnect (no new keys).
        if (!Settings.AutoReconnect || !_userWantsUnlocked || IsUnlocked || Busy)
            return;
        if (!Settings.IsLocal && _lastReachable == false)
            return;

        // Soft preflight — stay Locked with a clear status; never wipe CredMan.
        var hasPassword = !string.IsNullOrEmpty(Password)
            || !string.IsNullOrEmpty(VaultSecret(SecretAccounts.Password));
        if (!hasPassword)
        {
            Status = "locked";
            AppendLog("Automatic unlock skipped — no passphrase in Credential Manager");
            return;
        }
        if (Settings.IsLocal)
        {
            if (string.IsNullOrWhiteSpace(Settings.LocalVaultPath))
            {
                Status = "locked";
                AppendLog("Automatic unlock skipped — localVaultPath not set");
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(Settings.Endpoint)
                 || string.IsNullOrWhiteSpace(Settings.Bucket)
                 || string.IsNullOrEmpty(VaultSecret(SecretAccounts.SecretKey)))
        {
            Status = "locked";
            AppendLog("Automatic unlock skipped — S3 settings or CRYPTOMAKO_SECRET_KEY incomplete");
            return;
        }

        AppendLog(reason == "reconnect" ? "Reconnecting to vault…" : "Automatic unlock…");
        try
        {
            await UnlockAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // UnlockAsync already set Status=locked and logged; soft-fail stays Locked.
        }
    }

    public async Task ProbeAsync(CancellationToken ct = default)
    {
        Busy = true;
        try
        {
            var secretKey = VaultSecret(SecretAccounts.SecretKey);
            var proxyPass = _secrets.GetSecret(SecretAccounts.ProxyPassword);
            LastProbe = await S3Probe.ProbeAsync(Settings, secretKey, Preferences, proxyPass, ct);
            AppendLog($"probe dns={LastProbe.Dns} tcp={LastProbe.Tcp} https={LastProbe.Https} list={LastProbe.List} {LastProbe.Detail}");
            if (IsUnlocked)
                await CheckRemoteChangeAsync(ct);
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>
    /// Run Backup/Sync for one source (<paramref name="sourceId"/>) or all persisted sources when null.
    /// Soft-warn was at add time; Sync hard-fails on nested overlap.
    /// If the list is empty and <paramref name="sourceId"/> is null, falls back to the single
    /// BackupSource / VaultFolder fields (CLI/desktop one-shot).
    /// </summary>
    public async Task SyncAsync(string? sourceId = null, CancellationToken ct = default)
    {
        if (_session is null)
            throw new InvalidOperationException("unlock vault first");

        // Re-read backup-sources.json every Sync Now so adds/removes after Unlock are never stale.
        if (File.Exists(AppPaths.BackupSourcesPath))
        {
            BackupSources = BackupSourcesStore.LoadFromFile(AppPaths.BackupSourcesPath);
            RefreshBackupSourcesSummary();
            OnPropertyChanged(nameof(BackupSources));
        }

        var sources = BackupSources.Sources.ToList();
        if (!string.IsNullOrEmpty(sourceId))
        {
            var one = sources.FirstOrDefault(s => s.Id == sourceId);
            if (one is null)
                throw new InvalidOperationException("That backup folder is no longer in the list.");
            sources = [one];
        }
        else if (sources.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(BackupSource) || !Directory.Exists(BackupSource))
                throw new InvalidOperationException("add a backup source (or set Source path)");
            if (string.IsNullOrWhiteSpace(VaultFolder))
                throw new InvalidOperationException("vault folder name required");
            sources.Add(CreateBackupSourceEntry(BackupSource, VaultFolder.Trim()));
        }

        if (sources.Count > 0 &&
            global::CryptoMako.Vault.BackupSource.EnsureSourcePrefixedVaultFolders(sources))
        {
            // Listed sources still on bare host folder (pre-prefix layout): rewrite + persist.
            foreach (var s in sources)
            {
                var live = BackupSources.Sources.FirstOrDefault(x => x.Id == s.Id);
                if (live is not null)
                    live.VaultFolderName = s.VaultFolderName;
            }
            PersistBackupSources();
        }

        // Remount SMB sources on demand before Sync; fail-closed if unavailable.
        sources = PrepareBackupSourcesForSync(sources);
        BackupPathOverlap.ThrowIfOverlapping(sources);

        Busy = true;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var prev = Interlocked.Exchange(ref _backupSyncCts, linked);
        try { prev?.Cancel(); } catch { /* ignore */ }
        prev?.Dispose();
        ResetBackupProgress("scanning");
        OnPropertyChanged(nameof(IsBackupSyncRunning));
        OnPropertyChanged(nameof(IsBackupProgressVisible));
        try
        {
            var engine = new BackupSyncEngine();
            // One live limiter for the whole run (all sources); SaveSettings hot-reloads it.
            var bandwidthLimiter = UploadBandwidthLimiter.Live(Preferences);
            Volatile.Write(ref _liveBandwidthLimiter, bandwidthLimiter);
            var progress = new Progress<string>(p => AppendLog(p));
            var syncProgress = new Progress<BackupSyncProgressUpdate>(ApplyBackupProgress);
            var mode = AppPreferences.NormalizeBackupTransferMode(Preferences.BackupTransferMode);
            var modeVerb = mode == AppPreferences.BackupTransferModeSync ? "Sync" : "Backup";
            AppendLog($"{modeVerb.ToLowerInvariant()} mode ({mode}) starting for {sources.Count} source(s)");
            var uploaded = 0;
            var skipped = 0;
            var scanned = 0;
            var deleted = 0;
            long bytes = 0;
            long bytesScanned = 0;
            foreach (var src in sources)
            {
                linked.Token.ThrowIfCancellationRequested();
                AppendLog($"{modeVerb.ToLowerInvariant()} source {src.VaultFolderName} -> {src.Path}");
                BackupPhase = "scanning";
                BackupCurrentSourceName = src.VaultFolderName;
                BackupCurrentPath = src.Path;
                BackupProgressLabel = "Counting local files...";
                var result = await engine.SyncAsync(
                    _session,
                    src.Path,
                    src.VaultFolderName,
                    Preferences,
                    syncStatePath: AppPaths.SyncStatePath,
                    progress: progress,
                    syncProgress: syncProgress,
                    isSMB: src.IsSMB,
                    ct: linked.Token,
                    bandwidthLimiter: bandwidthLimiter);
                uploaded += result.FilesUploaded;
                skipped += result.FilesSkipped;
                scanned += result.FilesScanned;
                deleted += result.FilesDeleted;
                bytes += result.BytesUploaded;
                bytesScanned += result.BytesScanned;
                // Per-source stamp after successful walk + puts + Sync-mode prune.
                // Cancel/fail never reaches here for that source; earlier stamps are kept.
                MarkBackupSourceFullySynced(src.Id);
            }
            AppendLog($"{modeVerb.ToLowerInvariant()} done uploaded={uploaded} skipped={skipped} scanned={scanned} deleted={deleted} bytes={bytes}");
            Status = uploaded > 0
                ? $"{modeVerb.ToLowerInvariant()}ed {uploaded} files"
                : (scanned > 0 ? $"up-to-date ({scanned} files)" : $"{modeVerb.ToLowerInvariant()}: no files");
            BackupPhase = "done";
            BackupProgressPercent = 100;
            BackupFilesDone = uploaded + skipped;
            BackupFilesTotal = Math.Max(scanned, uploaded + skipped);
            BackupBytesDone = Math.Max(bytes, bytesScanned);
            BackupBytesTotal = Math.Max(bytesScanned, bytes);
            var deletedBit = deleted > 0
                ? $"; removed {deleted} vault-only item(s). Source untouched."
                : ". Source untouched.";
            if (scanned == 0)
                BackupProgressLabel = "Finished - no files found under backup sources" + deletedBit;
            else if (uploaded == 0)
                BackupProgressLabel = $"Finished - all {scanned} files up-to-date - {FormatBytes(bytesScanned)}" + deletedBit;
            else if (skipped > 0)
                BackupProgressLabel = $"Finished - {uploaded} uploaded, {skipped} up-to-date ({scanned} files total) - {FormatBytes(Math.Max(bytes, bytesScanned))}" + deletedBit;
            else
                BackupProgressLabel = $"Finished - {uploaded} files uploaded ({scanned} scanned) - {FormatBytes(bytes)}" + deletedBit;
                        BackupSpeedLabel = "";
            BackupEtaLabel = "";
            BackupCurrentPath = "";
            BackupCurrentSourceName = "";
        }
        catch (OperationCanceledException)
        {
            BackupPhase = "cancelled";
            BackupProgressLabel = "Cancelled";
            BackupSpeedLabel = "";
            BackupEtaLabel = "";
            throw;
        }
        catch (Exception ex)
        {
            BackupPhase = "error";
            BackupProgressLabel = "Sync error: " + ex.Message;
            AppendLog("sync error: " + ex.Message);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_backupSyncCts, linked))
            {
                _backupSyncCts = null;
                Volatile.Write(ref _liveBandwidthLimiter, null);
            }
            linked.Dispose();
            BackupCurrentSourceName = "";
            OnPropertyChanged(nameof(IsBackupSyncRunning));
            OnPropertyChanged(nameof(IsBackupProgressVisible));
            Busy = false;
            BackupBytesPerSecond = 0;
            BackupSpeedLabel = "";
            BackupEtaLabel = "";
        }
    }

    /// <summary>
    /// Stamp a source after one complete successful Backup/Sync run (walk + puts + Sync-mode prune).
    /// Cancel / failure must not call this. Safe to call from the UI thread.
    /// </summary>
    public void MarkBackupSourceFullySynced(string sourceId, DateTimeOffset? at = null)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return;
        var live = BackupSources.Sources.FirstOrDefault(x => x.Id == sourceId);
        if (live is null) return;
        live.LastFullSyncAt = at ?? DateTimeOffset.UtcNow;
        PersistBackupSources();
    }

    /// <summary>Add a source path. Soft-warns (log) on nested overlap; still persists the add.</summary>
    public string? AddBackupSource(string path, string? vaultFolderName = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path required", nameof(path));
        var warn = BackupPathOverlap.SoftWarnOnAdd(BackupSources.Sources, path);
        var src = CreateBackupSourceEntry(path, vaultFolderName);
        if (BackupSources.Sources.Any(s =>
                string.Equals(BackupPathOverlap.Resolve(s.Path), BackupPathOverlap.Resolve(src.Path),
                    OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal)))
        {
            AppendLog($"backup source already listed: {src.Path}");
            return warn;
        }
        BackupSources.Sources.Add(src);
        PersistBackupSources();
        if (warn is not null)
            AppendLog(warn);
        else
            AppendLog($"added backup source {src.VaultFolderName} ← {src.Path}");
        return warn;
    }

    public void RemoveBackupSource(string id)
    {
        var removed = BackupSources.Sources.FirstOrDefault(s => s.Id == id);
        var n = BackupSources.Sources.RemoveAll(s => s.Id == id);
        if (n > 0)
        {
            if (removed is not null && removed.IsSMB)
            {
                // Clear CredMan secret only — do not force-unmount shares open elsewhere.
                SMBBackupMount.DeletePassword(removed, _secrets);
            }
            PersistBackupSources();
            AppendLog($"removed backup source id={id}");
        }
    }

    public void PersistBackupSources()
    {
        BackupSources.SaveToFile(AppPaths.BackupSourcesPath);
        RefreshBackupSourcesSummary();
        OnPropertyChanged(nameof(BackupSources));
    }

    private void RefreshBackupSourcesSummary()
    {
        if (BackupSources.Sources.Count == 0)
            BackupSourcesSummary = "(none)";
        else
            BackupSourcesSummary = string.Join("\n",
                BackupSources.Sources.Select(s =>
                    (s.IsSMB ? "[SMB] " : "") + s.VaultFolderName + " <- " + s.DisplayLocation));

        var overlaps = BackupPathOverlap.FindOverlaps(BackupSources.Sources);
        if (overlaps.Count == 0)
            BackupOverlapWarning = "";
        else
        {
            var o = overlaps[0];
            BackupOverlapWarning =
                $"Overlap: '{o.ResolvedA}' overlaps '{o.ResolvedB}'. Sync will refuse until you remove or change one source.";
            if (overlaps.Count > 1)
                BackupOverlapWarning += $" (+{overlaps.Count - 1} more)";
        }
    }


    /// <summary>
    /// Mount smb:// (or UNC) via Windows networking, store password in Credential Manager,
    /// persist SMB metadata (never password) as a Backup source.
    /// </summary>
    public string? AddSMBShare(string urlString, string? username, string password, string? vaultFolderName = null)
    {
        var normalized = SMBSourceURL.Normalize(urlString);
        if (BackupSources.Sources.Any(s =>
                s.IsSMB && string.Equals(s.SmbURL, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            AppendLog("That SMB share is already in the list: " + normalized);
            return null;
        }

        var user = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        var mounted = SMBBackupMount.Mount(normalized, user, password ?? "");
        var src = global::CryptoMako.Vault.BackupSource.CreateSmb(
            normalized, mounted, user, vaultFolderName);
        SMBBackupMount.SavePassword(password ?? "", src, _secrets);

        var warn = BackupPathOverlap.SoftWarnOnAdd(BackupSources.Sources, src.Path);
        BackupSources.Sources.Add(src);
        PersistBackupSources();
        if (warn is not null)
            AppendLog(warn);
        else
            AppendLog($"added SMB source {normalized} -> {mounted}");
        return warn;
    }

    /// <summary>
    /// Remount SMB sources and refresh persisted UNC paths before Sync.
    /// Fail-closed: throws if any SMB share cannot be mounted — never pretend the tree is empty.
    /// </summary>
    public List<global::CryptoMako.Vault.BackupSource> PrepareBackupSourcesForSync(
        IReadOnlyList<global::CryptoMako.Vault.BackupSource> sources)
    {
        var prepared = new List<global::CryptoMako.Vault.BackupSource>();
        var changed = false;
        foreach (var source in sources)
        {
            if (source.IsSMB)
            {
                SMBBackupMount.EnsureMounted(source, _secrets);
                var live = BackupSources.Sources.FirstOrDefault(x => x.Id == source.Id);
                if (live is not null)
                {
                    if (!string.Equals(live.Path, source.Path, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(live.SmbURL, source.SmbURL, StringComparison.OrdinalIgnoreCase))
                    {
                        live.Path = source.Path;
                        live.SmbURL = source.SmbURL;
                        live.Kind = global::CryptoMako.Vault.BackupSource.KindSmb;
                        changed = true;
                    }
                }
            }
            else
            {
                if (!Directory.Exists(source.Path))
                    throw new InvalidOperationException(
                        SMBBackupMount.VolumeUnavailableMessage(source.Path));
            }
            prepared.Add(source);
        }
        if (changed)
            PersistBackupSources();
        return prepared;
    }

    private static global::CryptoMako.Vault.BackupSource CreateBackupSourceEntry(string path, string? vaultFolderName = null) =>
        global::CryptoMako.Vault.BackupSource.Create(path, vaultFolderName);

    private async Task CaptureVaultMetadataFingerprintAsync(CancellationToken ct)
    {
        if (_session is null) return;
        try
        {
            _vaultMetadataFingerprint = await _session.GetVaultMetadataFingerprintAsync(ct);
            RemoteChanged = false;
            AppendLog("vault metadata fingerprint captured");
        }
        catch (Exception ex)
        {
            AppendLog("vault metadata fingerprint: " + ex.Message.Replace('\n', ' '));
        }
    }

    /// <summary>Read-only ETag/size check; surfaces remount/refresh hint. No merge.</summary>
    public async Task CheckRemoteChangeAsync(CancellationToken ct = default)
    {
        if (_session is null || _vaultMetadataFingerprint is null) return;
        try
        {
            var now = await _session.GetVaultMetadataFingerprintAsync(ct);
            if (!string.Equals(now, _vaultMetadataFingerprint, StringComparison.Ordinal))
            {
                if (!RemoteChanged)
                {
                    RemoteChanged = true;
                    AppendLog("remote changed — remount/refresh");
                    if (!Status.Contains("remote changed", StringComparison.OrdinalIgnoreCase))
                        Status = "remote changed — remount/refresh";
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog("remote-change probe: " + ex.Message.Replace('\n', ' '));
        }
    }

    public void ReloadSettingsFromDisk()
    {
        Vaults = LoadVaultsSafe();
        if (ActiveVault is { } active)
            Settings = VaultProfilesStore.SettingsFor(active, AppPaths.SettingsPath).Clone();
        else if (File.Exists(AppPaths.SettingsPath))
            Settings = VaultSettings.LoadFromFile(AppPaths.SettingsPath);
        RaiseVaultsChanged();
        if (File.Exists(AppPaths.PreferencesPath))
            Preferences = AppPreferences.Deserialize(File.ReadAllText(AppPaths.PreferencesPath));
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(Preferences));
            OnPropertyChanged(nameof(BackupTransferMode));
            OnPropertyChanged(nameof(IsSyncTransferMode));
            OnPropertyChanged(nameof(TransferRunAllLabel));
            OnPropertyChanged(nameof(TransferRunVerb));
            OnPropertyChanged(nameof(TransferModeHelp));
        AppendLog("reloaded settings from disk");
    }


    private void ResetBackupProgress(string phase)
    {
        BackupPhase = phase;
        BackupProgressPercent = 0;
        BackupFilesDone = 0;
        BackupFilesTotal = 0;
        BackupBytesDone = 0;
        BackupBytesTotal = 0;
        BackupBytesPerSecond = 0;
        BackupCurrentPath = "";
        BackupCurrentSourceName = "";
        BackupProgressLabel = phase == "scanning" ? "Counting local files..." : "";
        BackupSpeedLabel = "";
        BackupEtaLabel = "";
        OnPropertyChanged(nameof(IsBackupProgressVisible));
    }

    private void ApplyBackupProgress(BackupSyncProgressUpdate u)
    {
        BackupPhase = u.Phase;
        BackupFilesDone = u.FilesDone;
        BackupFilesTotal = u.FilesTotal;
        BackupBytesDone = u.BytesDone;
        BackupBytesTotal = u.BytesTotal;
        BackupBytesPerSecond = u.BytesPerSecond;
        BackupCurrentPath = u.CurrentPath ?? "";
        // Counting has no known total - keep bar at 0 (Percent would be 100 if Done==Total).
        BackupProgressPercent = u.Phase == "scanning" ? 0 : DisplayProgressPercent(u);
        BackupProgressLabel = BuildBackupProgressLabel(u);
        BackupSpeedLabel = u.BytesPerSecond > 0 ? FormatRate(u.BytesPerSecond) : "";
        BackupEtaLabel = u.Phase == "scanning"
            ? ""
            : FormatEta(u.BytesDone, u.BytesTotal, u.BytesPerSecond);
        OnPropertyChanged(nameof(IsBackupProgressVisible));
    }


    /// <summary>
    /// UI percent for the progress label. Floor to avoid "{0:0}%" rounding 99.5+ to 100
    /// while files/bytes still remain; only show 100 when the engine reports completion.
    /// </summary>
    public static double DisplayProgressPercent(BackupSyncProgressUpdate u)
    {
        if (u.Phase is "done" or "pruning")
            return 100;
        if (u.Phase == "scanning" || !u.WalkFinished)
            return 0;
        var label = BackupUploadProgress.PercentLabel(
            walkFinished: u.WalkFinished,
            bytesUploaded: u.BytesDone,
            bytesToUpload: u.BytesTotal,
            jobFinished: false);
        if (label == "Scanning")
            return 0;
        if (label.EndsWith('%') && int.TryParse(label.AsSpan(0, label.Length - 1), out var pct))
        {
            // Floor already applied; keep below 100 while bytes remain.
            if (pct >= 100 && u.BytesTotal > 0 && u.BytesDone < u.BytesTotal)
                return 99;
            return Math.Min(100, pct);
        }
        return Math.Min(99, Math.Floor(u.Percent));
    }
    /// <summary>Pure label builder (unit-tested). Scanning checked before percent format.</summary>
    public static string BuildBackupProgressLabel(BackupSyncProgressUpdate u)
    {
        if (u.Phase == "scanning")
        {
            // macOS parity: count + bytes found so far + current relative path.
            // Never show a stuck upload percent during the scan.
            if (u.FilesScanned <= 0)
                return "Counting local files...";
            var pathBit = string.IsNullOrWhiteSpace(u.CurrentPath) ? "" : " - " + u.CurrentPath;
            return string.Format(
                CultureInfo.InvariantCulture,
                "Counting local files... - {0} files - {1} found so far{2}",
                u.FilesScanned,
                FormatBytes(u.BytesScanned),
                pathBit);
        }

        if (u.Phase == "pruning")
        {
            var pathBit = string.IsNullOrWhiteSpace(u.CurrentPath) ? "" : " - " + u.CurrentPath;
            return u.FilesDeleted > 0
                ? $"Removing vault-only files... ({u.FilesDeleted} removed){pathBit}"
                : $"Removing vault-only files...{pathBit}";
        }

        // After scan: uploaded / to-upload (skips do not inflate the denominator).
        if (u.WalkFinished && (u.FilesTotal > 0 || u.BytesTotal > 0 || u.FilesSkipped > 0))
        {
            if (u.FilesTotal == 0 && u.BytesTotal == 0)
            {
                return u.FilesSkipped > 0
                    ? $"All {u.FilesSkipped} files up-to-date - {FormatBytes(u.BytesScanned)}"
                    : "Scan complete — nothing to upload.";
            }
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:0}% - {1}/{2} files - {3}/{4}",
                DisplayProgressPercent(u),
                u.FilesDone,
                u.FilesTotal,
                FormatBytes(u.BytesDone),
                FormatBytes(u.BytesTotal));
        }

        if (u.FilesScanned > 0)
        {
            return u.FilesSkipped >= u.FilesScanned
                ? $"All {u.FilesSkipped} files up-to-date - {FormatBytes(u.BytesScanned)}"
                : $"Scanned {u.FilesScanned} files...";
        }

        return string.IsNullOrWhiteSpace(u.CurrentPath) ? u.Phase : u.CurrentPath;
    }


    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var u = -1;
        do { v /= 1024; u++; } while (v >= 1024 && u < units.Length - 1);
        return string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", v, units[u]);
    }

    /// <summary>
    /// Bandwidth label. Product rule: sizes = bytes (<see cref="FormatBytes"/>);
    /// rates = decimal bits/s (<c>bps</c>/<c>kbps</c>/<c>Mbps</c>/<c>Gbps</c>).
    /// Input is cleartext bytes/s.
    /// </summary>
    public static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "";
        var bits = bytesPerSecond * 8;
        if (bits < 1_000) return string.Format(CultureInfo.InvariantCulture, "{0:0} bps", bits);
        if (bits < 1_000_000) return string.Format(CultureInfo.InvariantCulture, "{0:0.0} kbps", bits / 1_000);
        if (bits < 1_000_000_000) return string.Format(CultureInfo.InvariantCulture, "{0:0.0} Mbps", bits / 1_000_000);
        return string.Format(CultureInfo.InvariantCulture, "{0:0.00} Gbps", bits / 1_000_000_000);
    }

    public static string FormatEta(long bytesDone, long bytesTotal, double bytesPerSecond)
    {
        if (bytesPerSecond <= 1 || bytesTotal <= bytesDone) return "";
        var remain = (bytesTotal - bytesDone) / bytesPerSecond;
        if (remain < 60) return string.Format(CultureInfo.InvariantCulture, "ETA {0:0}s", remain);
        if (remain < 3600) return string.Format(CultureInfo.InvariantCulture, "ETA {0:0.0}m", remain / 60);
        return string.Format(CultureInfo.InvariantCulture, "ETA {0:0.0}h", remain / 3600);
    }

    /// <summary>Host/UI log sink (Explorer connect, soft CfAPI notes).</summary>
    public void LogLine(string line) => AppendLog(line);

    private void AppendLog(string line)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        Log = string.IsNullOrEmpty(Log) ? $"[{stamp}] {line}" : Log + "\n" + $"[{stamp}] {line}";
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public async ValueTask DisposeAsync()
    {
        StopConnectivityMonitor();
        await LockAsync();
    }
}

