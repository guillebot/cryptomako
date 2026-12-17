using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Runtime.CompilerServices;
using CryptoMako.S3;
using CryptoMako.Vault;

namespace CryptoMako.App;

/// <summary>Shared host ViewModel: Vault / Backup / Settings parity with macOS tabs.</summary>
public sealed partial class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    public enum Tab { Vault, Backup, Settings }

    private readonly ISecretStore _secrets;
    private readonly LogBuffer _log = new();
    private Tab _selectedTab = Tab.Vault;
    private string _password = "";
    private string _backupSource = "";
    private string _vaultFolder = Environment.MachineName;
    private bool _busy;
    private CancellationTokenSource? _backupSyncCts;
    private readonly List<VaultController> _controllers = new();
    private VaultController? _draft;
    private string? _selectedId;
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
    private string _backupCountersLabel = "";
    /// <summary>macOS-style counter row: Discovered = Skipped + To upload · Uploaded · Remaining · failed.</summary>
    public string BackupCountersLabel
    {
        get => _backupCountersLabel;
        private set { if (_backupCountersLabel != value) { _backupCountersLabel = value; OnPropertyChanged(); } }
    }
    private string _backupSpeedLabel = "";
    private string _backupEtaLabel = "";
    private string _backupCurrentSourceName = "";


    public MainViewModel(ISecretStore? secrets = null)
    {
        _secrets = secrets ?? CompositeSecretStore.Default;
        Preferences = File.Exists(AppPaths.PreferencesPath)
            ? AppPreferences.Deserialize(File.ReadAllText(AppPaths.PreferencesPath))
            : new AppPreferences();
        Vaults = LoadVaultsSafe();
        PersistLegacyVaultInVaultsJson();
        _selectedId = Vaults.Default?.Id;
        if (VaultsLoadError is not null) AppendLog(VaultsLoadError);
        RebuildControllers();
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
    }

    // ---- vaults (multi-vault: one controller per vault, several unlocked at once) ----

    /// <summary>All configured vaults (vaults.json). Vault #1 is the migrated settings.json.</summary>
    public VaultProfilesStore Vaults { get; private set; }

    /// <summary>Message when vaults.json could not be read (the file is left unchanged and saving is refused).</summary>
    public static string? VaultsLoadError { get; private set; }

    public IReadOnlyList<VaultProfile> VaultProfiles => Vaults.Profiles;

    /// <summary>One live controller per vault, in vaults.json order.</summary>
    public IReadOnlyList<VaultController> Controllers => _controllers;

    /// <summary>The vault shown in the Vault tab (its fields, Unlock/Lock, lamps). Never null.</summary>
    public VaultController Selected =>
        _controllers.FirstOrDefault(c => c.Id == _selectedId) ?? _controllers.FirstOrDefault() ?? Draft;

    /// <summary>Before vault #1 exists: settings.json + legacy secret accounts (first save creates vault #1).</summary>
    private VaultController Draft => _draft ??= MakeController(null,
        File.Exists(AppPaths.SettingsPath) ? VaultSettings.LoadFromFile(AppPaths.SettingsPath) : new VaultSettings());

    /// <summary>The selected vault's profile (null before vault #1 exists).</summary>
    public VaultProfile? ActiveVault => Selected.Profile;

    public string ActiveVaultName => ActiveVault?.Name ?? "";

    public VaultSettings Settings => Selected.Settings;

    public VaultController? ControllerFor(string? id) => _controllers.FirstOrDefault(c => c.Id == id);

    public bool AnyUnlocked => _controllers.Any(c => c.IsUnlocked) || (_draft?.IsUnlocked ?? false);

    public int UnlockedCount => _controllers.Count(c => c.IsUnlocked);

    /// <summary>
    /// vaults.json keeps every vault's connection settings, vault #1 included. Older builds saved
    /// vault #1 to settings.json only, so its vaults.json entry can be stale (e.g. accessKey "").
    /// Copy settings.json into it once, and copy vault #1's secrets from the unsuffixed Credential
    /// Manager entries to its per-vault entries. settings.json and the old entries are kept.
    /// </summary>
    private void PersistLegacyVaultInVaultsJson()
    {
        if (Vaults.LoadError is not null) return;
        try
        {
            if (VaultProfilesStore.AdoptLegacySettings(Vaults, AppPaths.SettingsPath))
            {
                Vaults.Save(AppPaths.VaultsPath);
                AppendLog($"copied vault #1 settings from settings.json into {AppPaths.VaultsPath}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultProfilesFormatException)
        {
            AppendLog("could not update vaults.json with vault #1 settings: " + ex.Message);
        }
        var copied = VaultSecrets.MigrateLegacySecrets(_secrets, Vaults);
        if (copied.Count > 0)
            AppendLog("copied vault #1 secrets to per-vault Credential Manager entries: " + string.Join(", ", copied));
    }

    private static VaultProfilesStore LoadVaultsSafe()
    {
        try
        {
            var store = VaultProfilesStore.LoadOrReport(AppPaths.VaultsPath, AppPaths.SettingsPath);
            if (store.LoadError is not null) VaultsLoadError = store.LoadError;
            return store;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable for now (locked/permissions): do not let a later save replace it.
            VaultsLoadError = $"Cannot read the vault list {AppPaths.VaultsPath}: {ex.Message}. The file was left unchanged.";
            return new VaultProfilesStore { LoadError = VaultsLoadError };
        }
    }

    private VaultController MakeController(VaultProfile? profile, VaultSettings settings)
    {
        var c = new VaultController(profile, settings, _secrets, () => Preferences, AppendLog);
        c.PropertyChanged += OnControllerPropertyChanged;
        return c;
    }

    /// <summary>Keeps live controllers (and their sessions) for vaults that still exist; adds/removes the rest.</summary>
    private void RebuildControllers()
    {
        var keep = new List<VaultController>();
        foreach (var p in Vaults.Profiles)
        {
            var settings = VaultProfilesStore.SettingsFor(p, AppPaths.SettingsPath).Clone();
            var existing = _controllers.FirstOrDefault(c => c.Id == p.Id);
            if (existing is not null)
            {
                existing.Profile = p;
                if (!existing.IsUnlocked) existing.Settings = settings;
                keep.Add(existing);
            }
            else if (_draft is not null && p.UsesLegacyStorage)
            {
                // First save turned the draft into vault #1: keep its session.
                _draft.Profile = p;
                keep.Add(_draft);
                _draft = null;
            }
            else
                keep.Add(MakeController(p, settings));
        }
        foreach (var gone in _controllers.Where(c => !keep.Contains(c)))
            gone.PropertyChanged -= OnControllerPropertyChanged;
        _controllers.Clear();
        _controllers.AddRange(keep);
        if (_controllers.Count > 0 && _controllers.All(c => c.Id != _selectedId))
            _selectedId = _controllers[0].Id;
    }

    /// <summary>Raised when any vault (not only the selected one) changes state.</summary>
    public event EventHandler<VaultController>? VaultStateChanged;

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not VaultController c) return;
        VaultStateChanged?.Invoke(this, c);
        OnPropertyChanged(nameof(Controllers));
        OnPropertyChanged(nameof(AnyUnlocked));
        if (!ReferenceEquals(c, Selected)) return;
        switch (e.PropertyName)
        {
            case nameof(VaultController.Status):
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusTrayLabel));
                break;
            case nameof(VaultController.IsUnlocked):
                OnPropertyChanged(nameof(IsUnlocked));
                OnPropertyChanged(nameof(Session));
                OnPropertyChanged(nameof(ProbeTrayLabel));
                OnPropertyChanged(nameof(StatusTrayLabel));
                break;
            case nameof(VaultController.Busy):
                OnPropertyChanged(nameof(Busy));
                OnPropertyChanged(nameof(StatusTrayLabel));
                break;
            case nameof(VaultController.LastProbe):
                OnPropertyChanged(nameof(LastProbe));
                OnPropertyChanged(nameof(ProbeTrayLabel));
                break;
            case nameof(VaultController.RemoteChanged):
                OnPropertyChanged(nameof(RemoteChanged));
                OnPropertyChanged(nameof(RemoteChangeHint));
                break;
            case nameof(VaultController.ExplorerViewer):
            case nameof(VaultController.IsExplorerViewerConnected):
                OnPropertyChanged(nameof(ExplorerViewer));
                OnPropertyChanged(nameof(IsExplorerViewerConnected));
                break;
        }
    }

    private string? VaultSecret(string baseAccount) => Selected.Secret(baseAccount);

    private void RaiseVaultsChanged()
    {
        OnPropertyChanged(nameof(Vaults));
        OnPropertyChanged(nameof(VaultProfiles));
        OnPropertyChanged(nameof(Controllers));
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(ActiveVault));
        OnPropertyChanged(nameof(ActiveVaultName));
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(LastProbe));
        OnPropertyChanged(nameof(IsExplorerViewerConnected));
        OnPropertyChanged(nameof(RemoteChanged));
        OnPropertyChanged(nameof(RemoteChangeHint));
    }

    /// <summary>Choose which vault the Vault tab shows. Other vaults stay unlocked (multi-vault).</summary>
    public Task SelectVaultAsync(string idOrName)
    {
        var target = Vaults.Find(idOrName);
        if (target.Id == _selectedId) return Task.CompletedTask;
        _selectedId = target.Id;
        Vaults.Use(target.Id); // remembered as the default for the CLI and next launch
        Vaults.Save(AppPaths.VaultsPath);
        Password = "";
        RaiseVaultsChanged();
        return Task.CompletedTask;
    }

    /// <summary>Add a vault (name defaults to the bucket). Secrets are stored per vault.</summary>
    public VaultProfile AddVault(string? name, VaultSettings settings, string? password = null, string? secretKey = null,
        bool removeFromPcWhenLocked = false)
    {
        var p = Vaults.Add(name, settings);
        p.RemoveFromMacWhenLocked = removeFromPcWhenLocked;
        if (Vaults.Profiles.Count == 1) Vaults.DefaultVaultId = p.Id;
        Vaults.Save(AppPaths.VaultsPath);
        if (!string.IsNullOrEmpty(password)) VaultSecrets.Set(_secrets, SecretAccounts.Password, p, password);
        if (!string.IsNullOrEmpty(secretKey)) VaultSecrets.Set(_secrets, SecretAccounts.SecretKey, p, secretKey);
        RebuildControllers();
        ControllerFor(p.Id)?.StartConnectivityMonitor();
        RaiseVaultsChanged();
        AppendLog($"added vault \"{p.Name}\"");
        return p;
    }

/// <summary>Object store for connection fields that are not saved yet (Add Vault window).</summary>
    public IObjectStore OpenStoreFor(VaultSettings settings, string? secretKey)
    {
        if (settings.IsLocal)
        {
            if (string.IsNullOrWhiteSpace(settings.LocalVaultPath))
                throw new InvalidOperationException("Choose the vault folder.");
            return new DirectoryObjectStore(Path.GetFullPath(settings.LocalVaultPath));
        }
        if (string.IsNullOrWhiteSpace(settings.Endpoint) || string.IsNullOrWhiteSpace(settings.Bucket))
            throw new InvalidOperationException("Enter the endpoint and bucket.");
        if (string.IsNullOrWhiteSpace(settings.AccessKey))
            throw new InvalidOperationException("Enter the access key ID.");
        if (string.IsNullOrEmpty(secretKey))
            throw new InvalidOperationException("Enter the secret access key.");
        return VaultController.OpenS3Store(settings, secretKey, Preferences, _secrets.GetSecret(SecretAccounts.ProxyPassword));
    }

    /// <summary>
    /// Add Vault window (macOS 1.2.x): open an existing format-8 vault (checked with the password before it is
    /// saved) or create a new one (empty location only, write preflight first, then the normal unlock path).
    /// The new vault is unlocked afterwards. Returns the saved profile.
    /// </summary>
    public async Task<VaultProfile> AddVaultFromWindowAsync(AddVaultRequest r, CancellationToken ct = default)
    {
        var settings = r.Settings.Clone();
        settings.NormalizeForSave();
        // Name rules are checked before anything touches the storage.
        var name = string.IsNullOrWhiteSpace(r.Name)
            ? VaultProfilesStore.SuggestName(settings, Vaults.Profiles.Select(p => p.Name))
            : r.Name.Trim();
        if (Vaults.Profiles.Any(p => string.Equals(p.Name.Replace(" ", ""), name.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A vault named \"{name}\" already exists.");
        var store = OpenStoreFor(settings, settings.IsLocal ? null : r.SecretKey);
        try
        {
            if (r.Mode == AddVaultMode.CreateNew)
            {
                if (VaultCreator.PasswordProblem(r.Password, r.ConfirmPassword) is { } problem)
                    throw new VaultCreator.CreateException(VaultCreator.CreateException.Kind.WeakPassword, problem);
                if (settings.IsLocal) Directory.CreateDirectory(Path.GetFullPath(settings.LocalVaultPath));
                AppendLog($"creating vault \"{name}\" at {(settings.IsLocal ? settings.LocalVaultPath : settings.Bucket + "/" + settings.NormalizedPrefix)}…");
                var created = await VaultCreator.CreateAsync(store, settings.NormalizedPrefix, r.Password,
                    bucket: settings.IsLocal ? null : settings.Bucket, rootLabel: name, ct: ct);
                await created.DisposeAsync();
            }
            else
            {
                var (probe, _) = await VaultCreator.ProbeAsync(store, settings.NormalizedPrefix, ct);
                if (probe != VaultCreator.ProbeResult.ExistingVault)
                    throw new InvalidOperationException(probe == VaultCreator.ProbeResult.Empty
                        ? "No vault found at this location (no vault.cryptomator). Check the prefix, or choose Create New Vault."
                        : "Only part of a vault was found here (vault.cryptomator missing). Nothing was changed.");
                if (!string.IsNullOrEmpty(r.Password))
                {
                    var check = await VaultSession.UnlockAsync(store, settings.NormalizedPrefix, r.Password, ct: ct);
                    await check.DisposeAsync();
                }
            }
        }
        catch (Exception ex) when (ex is not VaultCreator.CreateException && !settings.IsLocal)
        {
            throw new InvalidOperationException(S3ErrorExplainer.HumanReadable(ex, settings.Bucket), ex);
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }

        // macOS parity: the vault password is always kept in this vault's Credential Manager entry,
        // so automatic unlock at launch works (macOS saves it to the Keychain when a vault is added).
        var p = AddVault(name, settings, string.IsNullOrEmpty(r.Password) ? null : r.Password, settings.IsLocal ? null : r.SecretKey,
            r.RemoveFromPcWhenLocked);
        await SelectVaultAsync(p.Id);
        if (!string.IsNullOrEmpty(r.Password))
            await UnlockVaultAsync(p.Id, r.Password, ct);
        AddVaultDraft.Delete(AppPaths.AddVaultDraftPath);
        return p;
    }

    /// <summary>
    /// "Back Up Vault Key…": copies masterkey.cryptomator + vault.cryptomator (both still encrypted with the vault
    /// password) into a dated folder. Works while locked. Returns the folder.
    /// </summary>
    public async Task<string> BackUpVaultKeyAsync(string? id, string destinationParent, CancellationToken ct = default)
    {
        var c = (id is null ? Selected : ControllerFor(id)) ?? throw new InvalidOperationException("No such vault.");
        var store = c.OpenStore();
        try
        {
            var dir = await VaultKeyBackup.BackUpAsync(store, c.Settings.NormalizedPrefix, c.Name, destinationParent, ct: ct)
                .ConfigureAwait(false);
            AppendLog($"[{c.Name}] vault key backed up to {dir}");
            return dir;
        }
        catch (Exception ex) when (!c.Settings.IsLocal)
        {
            throw new InvalidOperationException(S3ErrorExplainer.HumanReadable(ex, c.Settings.Bucket), ex);
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }
    }

    public void RenameVault(string idOrName, string newName)
    {
        var p = Vaults.Rename(idOrName, newName);
        Vaults.Save(AppPaths.VaultsPath);
        RebuildControllers();
        RaiseVaultsChanged();
        AppendLog($"renamed vault → \"{p.Name}\"");
    }

    /// <summary>Per-vault "Remove from this PC when locked" (vaults.json removeFromMacWhenLocked).</summary>
    public void SetRemoveWhenLocked(string idOrName, bool on)
    {
        var p = Vaults.Find(idOrName);
        if (p.RemoveFromMacWhenLocked == on) return;
        p.RemoveFromMacWhenLocked = on;
        Vaults.Save(AppPaths.VaultsPath);
        RaiseVaultsChanged();
        AppendLog($"[{p.Name}] remove from this PC when locked: {(on ? "on" : "off")}");
    }

    /// <summary>Remove a vault profile and its stored secrets. Nothing on the storage is deleted.</summary>
    public async Task RemoveVaultAsync(string idOrName)
    {
        var p = Vaults.Find(idOrName);
        if (ControllerFor(p.Id) is { } c)
        {
            c.StopConnectivityMonitor();
            if (c.IsUnlocked) await LockVaultAsync(p.Id, respectRemoveSetting: false);
        }
        Vaults.Remove(p.Id);
        Vaults.Save(AppPaths.VaultsPath);
        VaultSecrets.DeleteAll(_secrets, p);
        RebuildControllers();
        RaiseVaultsChanged();
        AppendLog($"removed vault \"{p.Name}\" (nothing on the storage was deleted)");
    }

    /// <summary>
    /// Host hook for Lock with "Remove from this PC when locked" (Desktop: wait for Explorer write-backs,
    /// ask Keep Waiting / Lock Without Removing / Cancel Lock, remove the sync root). When null or the
    /// setting is off, Lock only disconnects (today's behavior).
    /// </summary>
    public Func<VaultController, LockRemovalPurpose, Task<LockRemovalOutcome>>? LockRemovalHandler { get; set; }

    /// <summary>"Locking…" state + progress for the UI; also rejects repeated Lock clicks while a lock runs.</summary>
    public LockActivity LockActivity { get; } = new();

    /// <summary>Lock one vault. Returns false when the user cancelled the lock (or a lock of it is already running).</summary>

    public async Task<bool> LockVaultAsync(string? id, bool respectRemoveSetting = true, LockRemovalPurpose purpose = LockRemovalPurpose.Lock)
    {
        var c = id is null ? Selected : ControllerFor(id) ?? (_draft?.Id == id ? _draft : null);
        if (c is null) return true;
        long ticket;
        while ((ticket = LockActivity.TryBegin(new[] { c.Id }, c.Name)) == 0)
        {
            // A Lock click while this vault is already locking is ignored (no second prompt).
            // Quit waits for the running lock instead, so it never mistakes it for "Cancel".
            if (purpose != LockRemovalPurpose.Quit)
            {
                AppendLog($"[{c.Name}] lock already in progress — ignoring repeated Lock");
                return false;
            }
            await Task.Delay(200).ConfigureAwait(true);
        }
        using var progress = LockProgress.Push(step => LockActivity.Report(ticket, step));
        try
        {
            return await LockVaultCoreAsync(c, respectRemoveSetting, purpose);
        }
        finally
        {
            LockActivity.End(ticket);
        }
    }

    private async Task<bool> LockVaultCoreAsync(VaultController c, bool respectRemoveSetting, LockRemovalPurpose purpose)
    {
        AppendLog($"[{c.Name}] locking…");
        if (respectRemoveSetting && c.RemoveWhenLocked && LockRemovalHandler is { } handler)
        {
            var outcome = await handler(c, purpose);
            switch (outcome.Kind)
            {
                case LockRemovalOutcomeKind.Cancelled:
                    AppendLog($"[{c.Name}] lock cancelled — still unlocked");
                    return false;
                case LockRemovalOutcomeKind.Removed:
                    AppendLog(outcome.PreservedAt is null
                        ? $"[{c.Name}] locked and removed from this PC"
                        : $"[{c.Name}] locked and removed from this PC; unsynced files kept in {outcome.PreservedAt}");
                    break;
                case LockRemovalOutcomeKind.LockedKeepingOnPc:
                    AppendLog($"[{c.Name}] locked without removing (pending changes stay on this PC)");
                    break;
                case LockRemovalOutcomeKind.LockedRemovalFailed:
                    AppendLog($"[{c.Name}] locked, but removing it from this PC failed: {outcome.Error}");
                    break;
            }
            CancelBackupSyncFor(c);
            if (c.IsUnlocked) await c.LockSessionAsync();
            return true;
        }
        CancelBackupSyncFor(c);
        LockProgress.Report("disconnecting Explorer");
        await c.LockSessionAsync();
        return true;
    }

    /// <summary>Lock every unlocked vault (tray "Lock All"). Returns false if any lock was cancelled.</summary>
    public async Task<bool> LockAllAsync(LockRemovalPurpose purpose = LockRemovalPurpose.Lock)
    {
        var targets = _controllers.Where(c => c.IsUnlocked || (purpose == LockRemovalPurpose.Quit && c.RemoveWhenLocked)).ToList();
        if (targets.Count == 0)
        {
            if (_draft?.IsUnlocked == true) await _draft.LockSessionAsync();
            return true;
        }
        var ticket = LockActivity.TryBegin(targets.Select(c => c.Id), targets.Count == 1 ? targets[0].Name : "all vaults");
        while (ticket == 0 && purpose == LockRemovalPurpose.Quit)
        {
            await Task.Delay(200).ConfigureAwait(true);
            ticket = LockActivity.TryBegin(targets.Select(c => c.Id), targets.Count == 1 ? targets[0].Name : "all vaults");
        }
        if (ticket == 0)
        {
            AppendLog("lock already in progress — ignoring repeated Lock All");
            return false;
        }
        using var progress = LockProgress.Push(step => LockActivity.Report(ticket, step));
        try
        {
            var ok = true;
            foreach (var c in targets)
                ok &= await LockVaultCoreAsync(c, respectRemoveSetting: true, purpose: purpose);
            if (_draft?.IsUnlocked == true) await _draft.LockSessionAsync();
            return ok;
        }
        finally
        {
            LockActivity.End(ticket);
        }
    }

    public async Task UnlockVaultAsync(string id, string? password = null, CancellationToken ct = default)
    {
        var c = ControllerFor(id) ?? throw new InvalidOperationException("No such vault.");
        await c.UnlockAsync(password, ct);
        RememberPasswordAfterUnlock(c, password);
    }

    /// <summary>
    /// macOS parity (VaultController.unlock saves snapshotPassword to the vault's Keychain item
    /// "vault-password.&lt;id&gt;" after a successful unlock): after a successful unlock with a typed
    /// password, keep it in this vault's Credential Manager entry
    /// (CryptoMako/CRYPTOMAKO_PASSWORD.&lt;id&gt;), so "Automatic connect / reconnect" can unlock at launch.
    /// A failed unlock never reaches here, so a wrong password is not saved. Never throws.
    /// </summary>
    internal void RememberPasswordAfterUnlock(VaultController c, string? typedPassword)
    {
        if (string.IsNullOrEmpty(typedPassword)) return;
        try
        {
            if (VaultSecrets.Get(_secrets, SecretAccounts.Password, c.Profile) == typedPassword) return;
            VaultSecrets.Set(_secrets, SecretAccounts.Password, c.Profile, typedPassword);
            AppendLog($"[{c.Name}] vault password saved to {(WindowsCredentialStore.IsSupported ? "Credential Manager" : "the secret store")} (macOS saves it to the Keychain after unlock)");
        }
        catch (Exception ex)
        {
            AppendLog($"[{c.Name}] could not save the vault password: " + ex.Message);
        }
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
    /// <summary>True when the selected vault's vault.cryptomator fingerprint changed since unlock (no merge).</summary>
    public bool RemoteChanged => Selected.RemoteChanged;

    public string RemoteChangeHint =>
        RemoteChanged ? "remote changed — remount/refresh" : "";

    public Tab SelectedTab
    {
        get => _selectedTab;
        set { if (_selectedTab != value) { _selectedTab = value; OnPropertyChanged(); } }
    }

    /// <summary>Selected vault's status line; Backup results are written there too.</summary>
    public string Status
    {
        get => Selected.Status;
        private set { if (Selected.Status != value) { Selected.Status = value; } }
    }

    public string Log => _log.Text;

    /// <summary>Changes whenever a log line is appended (UI skips work when unchanged).</summary>
    public long LogVersion => _log.Version;

    /// <summary>Lines the on-screen log view shows (the newest ones); the full buffer stays in memory.</summary>
    public const int LogViewLines = 300;

    /// <summary>Newest <see cref="LogViewLines"/> log lines, for the log view.</summary>
    public string LogTail(int maxLines = LogViewLines) => _log.Tail(maxLines);

    /// <summary>True when this vault's password is saved in Credential Manager (macOS hasSavedCredentials).</summary>
    public bool HasSavedPassword(VaultController? c)
    {
        if (c is null) return false;
        try { return !string.IsNullOrEmpty(VaultSecrets.Get(_secrets, SecretAccounts.Password, c.Profile)); }
        catch { return false; }
    }

    /// <summary>macOS VaultFieldLabels.vaultPasswordKeepPrompt.</summary>
    public const string SavedPasswordPlaceholder = "Leave empty to keep the saved one";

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

    /// <summary>True while a Backup/Sync run or the selected vault is working.</summary>
    public bool Busy
    {
        get => _busy || Selected.Busy;
        private set { if (_busy != value) { _busy = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusTrayLabel)); } }
    }

    /// <summary>Selected vault unlocked.</summary>
    public bool IsUnlocked => Selected.IsUnlocked;

    /// <summary>Selected vault's live session while unlocked; null when locked.</summary>
    public VaultSession? Session => Selected.Session;

    public string StatusTrayLabel
    {
        get
        {
            if (Busy) return "busy…";
            if (_controllers.Count > 1)
            {
                var n = UnlockedCount;
                return n == 0 ? "all locked" : $"{n} of {_controllers.Count} unlocked";
            }
            return IsUnlocked ? "unlocked" : Status;
        }
    }

    /// <summary>Selected vault's soft CfAPI viewer.</summary>
    public IExplorerViewer? ExplorerViewer
    {
        get => Selected.ExplorerViewer;
        set => Selected.BindExplorerViewer(value);
    }

    public bool IsExplorerViewerConnected => Selected.IsExplorerViewerConnected;

    /// <summary>Bind (or clear) the selected vault's live soft CfAPI provider so Lock can Disconnect it.</summary>
    public void BindExplorerViewer(IExplorerViewer? viewer) => Selected.BindExplorerViewer(viewer);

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

    public S3ProbeResult? LastProbe => Selected.LastProbe;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Live limiter for the in-flight Sync (null when idle).</summary>
    private UploadBandwidthLimiter? _liveBandwidthLimiter;

    /// <summary>Writes app-preferences.json only (used by the Debug logs checkbox; never touches vaults.json).</summary>
    public void SavePreferencesOnly()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.PreferencesPath)!);
        File.WriteAllText(AppPaths.PreferencesPath, Preferences.Serialize());
    }

    public void SaveSettings()
    {
        Settings.NormalizeForSave();
        if (ActiveVault is { } active)
        {
            // Every vault, vault #1 included, keeps its settings in vaults.json.
            active.Settings = Settings.Clone();
            Vaults.Save(AppPaths.VaultsPath);
            // Vault #1 also mirrors them to settings.json, which older builds and the CLI read.
            if (active.UsesLegacyStorage)
                Settings.SaveToFile(AppPaths.SettingsPath);
        }
        else
        {
            // No vault yet: settings.json; the first save migrates it into vault #1.
            Settings.SaveToFile(AppPaths.SettingsPath);
            Vaults = LoadVaultsSafe();
            foreach (var created in Vaults.Profiles) VaultSecrets.AdoptDraftSecrets(_secrets, created);
            PersistLegacyVaultInVaultsJson();
            RebuildControllers();
            RaiseVaultsChanged();
        }
        Preferences.ClampSyncWorkers();
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.PreferencesPath)!);
        File.WriteAllText(AppPaths.PreferencesPath, Preferences.Serialize());
        // macOS parity (VaultController.save stores a non-empty password in the Keychain).
        if (!string.IsNullOrEmpty(Password) && (ActiveVault is not null || _draft is not null))
        {
            try
            {
                VaultSecrets.Set(_secrets, SecretAccounts.Password, ActiveVault, Password);
                AppendLog("vault password saved to " + (WindowsCredentialStore.IsSupported ? "Credential Manager" : "the secret store"));
            }
            catch (Exception ex) { AppendLog("could not save the vault password: " + ex.Message); }
        }
        AppendLog($"saved settings → {(ActiveVault is null ? AppPaths.SettingsPath : ActiveVault.UsesLegacyStorage ? AppPaths.VaultsPath + " (mirrored to settings.json)" : AppPaths.VaultsPath)}");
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

    /// <summary>Save the selected vault's passphrase (and optionally its S3 secret key) to Credential Manager.</summary>
    public void SavePasswordToStore()
    {
        if (string.IsNullOrEmpty(Password))
            throw new InvalidOperationException("password empty");
        VaultSecrets.Set(_secrets, SecretAccounts.Password, ActiveVault, Password);
        Password = ""; // drop plaintext from UI binding after persist
        AppendLog($"saved {SecretAccounts.Password} to {(WindowsCredentialStore.IsSupported ? "Credential Manager" : "process env")}");
    }

    /// <summary>Save the selected vault's S3 secret key (per vault, never in JSON).</summary>
    public void SaveSecretKeyToStore(string secretKey)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
            throw new InvalidOperationException("secret key empty");
        VaultSecrets.Set(_secrets, SecretAccounts.SecretKey, ActiveVault, secretKey.Trim());
        AppendLog($"saved {SecretAccounts.SecretKey} for \"{Selected.Name}\"");
    }

    /// <summary>Unlock the selected vault (other unlocked vaults stay unlocked).</summary>
    public async Task UnlockAsync(CancellationToken ct = default)
    {
        var password = Password;
        var target = Selected;
        try
        {
            await target.UnlockAsync(password, ct);
            RememberPasswordAfterUnlock(target, password);
        }
        finally
        {
            Password = ""; // passphrase only needed for unlock; saved to Credential Manager above
        }
    }

    /// <summary>Lock the selected vault (honors "Remove from this PC when locked").</summary>
    public async Task LockAsync(bool clearWantUnlocked = true)
    {
        Password = "";
        if (!clearWantUnlocked)
        {
            CancelBackupSyncFor(Selected);
            await Selected.LockSessionAsync(clearWantUnlocked: false);
            return;
        }
        await LockVaultAsync(Selected.Id.Length == 0 ? null : Selected.Id);
    }

    /// <summary>Cancel an in-flight Backup Sync (no-op if idle). Does not wipe CredMan.</summary>
    public void CancelBackupSync()
    {
        try { _backupSyncCts?.Cancel(); }
        catch { /* ignore */ }
        OnPropertyChanged(nameof(IsBackupSyncRunning));
        AppendLog("Backup Sync cancel requested");
    }

    private readonly HashSet<string> _backupSyncVaultIds = new();

    /// <summary>Lock High for one vault: cancel the running Backup/Sync if it writes into that vault.</summary>
    private void CancelBackupSyncFor(VaultController c)
    {
        bool hit;
        lock (_backupSyncVaultIds) hit = _backupSyncVaultIds.Count == 0 || _backupSyncVaultIds.Contains(c.Id);
        if (hit && IsBackupSyncRunning) CancelBackupSync();
    }

    /// <summary>Disconnect the selected vault's soft CfAPI viewer. Does not unregister the sync root.</summary>
    public void DisconnectExplorerViewer() => Selected.DisconnectExplorerViewer();

    /// <summary>Start the ≈20 s probe / automatic connect monitor for every vault.</summary>
    public void StartConnectivityMonitor()
    {
        foreach (var c in _controllers) c.StartConnectivityMonitor();
        if (_controllers.Count == 0) Draft.StartConnectivityMonitor();
    }

    public void StopConnectivityMonitor()
    {
        foreach (var c in _controllers) c.StopConnectivityMonitor();
        _draft?.StopConnectivityMonitor();
    }

    /// <summary>Selected vault's "Automatic connect / reconnect" toggled (persists via SaveSettings).</summary>
    public async Task OnAutoReconnectChangedAsync(CancellationToken ct = default)
    {
        SaveSettings();
        await Selected.OnAutoReconnectChangedAsync(ct);
    }

    /// <summary>Launch hook: start monitors; each vault with automatic connect tries to unlock once.</summary>
    public async Task InitializeConnectivityAsync(CancellationToken ct = default)
    {
        var all = _controllers.Count == 0 ? new List<VaultController> { Draft } : _controllers.ToList();
        await Task.WhenAll(all.Select(c => c.InitializeConnectivityAsync(ct)));
    }

    /// <summary>Vaults that start locked with "Remove from this PC when locked" (launch cleanup, macOS 1.2.3).</summary>
    public IReadOnlyList<VaultController> VaultsToCleanAtLaunch(Func<VaultController, bool> locationPresent) =>
        _controllers.Where(c => !c.IsUnlocked && LockRemovalPolicy.ShouldRemoveAtLaunch(
            c.RemoveWhenLocked, willAutoUnlock: c.Settings.AutoReconnect, locationPresent(c))).ToList();


    public Task ProbeAsync(CancellationToken ct = default) => Selected.ProbeAsync(ct);

    public Task CheckRemoteChangeAsync(CancellationToken ct = default) => Selected.CheckRemoteChangeAsync(ct);


    public async Task SyncAsync(string? sourceId = null, CancellationToken ct = default)
    {
        if (!AnyUnlocked)
            throw new InvalidOperationException("unlock a vault first");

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

        // Per-source destination vault (macOS 1.0.24/1.2.0): removed destinations and locked vaults
        // are skipped with a note, never silently redirected to another vault.
        var plan = new List<(global::CryptoMako.Vault.BackupSource Src, VaultController Dest)>();
        foreach (var src in sources)
        {
            var profile = src.ResolveDestination(Vaults.Profiles);
            var dest = profile is null ? (_controllers.Count == 0 && _draft is not null ? _draft : null) : ControllerFor(profile.Id);
            if (dest is null)
            {
                AppendLog($"skipped {src.VaultFolderName}: its destination vault was removed (pick a vault for it)");
                continue;
            }
            if (dest.Session is null)
            {
                AppendLog($"skipped {src.VaultFolderName}: vault \"{dest.Name}\" is locked");
                continue;
            }
            plan.Add((src, dest));
        }
        if (plan.Count == 0)
            throw new InvalidOperationException(sources.Count == 1
                ? "Unlock the destination vault of this source first."
                : "None of the sources' destination vaults are unlocked.");
        lock (_backupSyncVaultIds)
        {
            _backupSyncVaultIds.Clear();
            foreach (var (_, d) in plan) _backupSyncVaultIds.Add(d.Id);
        }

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
            // Not Progress<T>: that posts every report to the UI thread's SynchronizationContext.
            // These callbacks run on the engine's worker threads; the window polls for changes
            // a few times a second (see MainWindow backup UI timer).
            var progress = new InlineProgress<string>(AppendLog);
            var syncProgress = new InlineProgress<BackupSyncProgressUpdate>(ApplyBackupProgress);
            var mode = AppPreferences.NormalizeBackupTransferMode(Preferences.BackupTransferMode);
            var modeVerb = mode == AppPreferences.BackupTransferModeSync ? "Sync" : "Backup";
            AppendLog($"{modeVerb.ToLowerInvariant()} mode ({mode}) starting for {plan.Count} source(s)");
            var uploaded = 0;
            var skipped = 0;
            var scanned = 0;
            var deleted = 0;
            long bytes = 0;
            long bytesScanned = 0;
            foreach (var (src, dest) in plan)
            {
                linked.Token.ThrowIfCancellationRequested();
                var destSession = dest.Session
                    ?? throw new InvalidOperationException($"vault \"{dest.Name}\" was locked during the run");
                AppendLog($"{modeVerb.ToLowerInvariant()} source {src.VaultFolderName} -> {src.Path} → vault \"{dest.Name}\"");
                BackupPhase = "scanning";
                BackupCurrentSourceName = src.VaultFolderName + " → " + dest.Name;
                BackupCurrentPath = src.Path;
                BackupProgressLabel = "Counting local files...";
                // Run the engine from the thread pool so none of its synchronous parts
                // (planning, state file IO, hashing) run on the UI thread.
                var result = await Task.Run(() => engine.SyncAsync(
                    destSession,
                    src.Path,
                    src.VaultFolderName,
                    Preferences,
                    syncStatePath: AppPaths.SyncStatePathFor(dest.Profile),
                    progress: progress,
                    syncProgress: syncProgress,
                    isSMB: src.IsSMB,
                    ct: linked.Token,
                    bandwidthLimiter: bandwidthLimiter)).ConfigureAwait(true);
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
            BackupProgressLabel = "Sync error: " + DescribeError(ex);
            AppendLog("sync error: " + DescribeError(ex));
            AppLog.Error("backup/sync run stopped by error", ex);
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
            lock (_backupSyncVaultIds) _backupSyncVaultIds.Clear();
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
        src.DestinationVaultId = ActiveVault?.Id;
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

    /// <summary>Change which vault a source backs up into (Backup tab "→ vault" picker).</summary>
    public void SetBackupDestination(string sourceId, string vaultId)
    {
        var live = BackupSources.Sources.FirstOrDefault(s => s.Id == sourceId)
            ?? throw new InvalidOperationException("That backup folder is no longer in the list.");
        var p = Vaults.Find(vaultId);
        live.DestinationVaultId = p.Id;
        PersistBackupSources();
        AppendLog($"backup source {live.VaultFolderName} → vault \"{p.Name}\"");
    }

    /// <summary>"→ Name", "→ Name (locked)" or "→ removed vault" for the Backup list.</summary>
    public string DestinationLabel(global::CryptoMako.Vault.BackupSource s)
    {
        var p = s.ResolveDestination(Vaults.Profiles);
        if (p is null) return Vaults.Profiles.Count == 0 ? "" : "→ removed vault (pick one)";
        var c = ControllerFor(p.Id);
        return "→ " + p.Name + (c?.IsUnlocked == true ? "" : " (locked)");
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
                    (s.IsSMB ? "[SMB] " : "") + s.VaultFolderName + " <- " + s.DisplayLocation + " " + DestinationLabel(s)));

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
        src.DestinationVaultId = ActiveVault?.Id;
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

    public void ReloadSettingsFromDisk()
    {
        Vaults = LoadVaultsSafe();
        PersistLegacyVaultInVaultsJson();
        RebuildControllers();
        if (_controllers.Count == 0 && _draft is not null && File.Exists(AppPaths.SettingsPath) && !_draft.IsUnlocked)
            _draft.Settings = VaultSettings.LoadFromFile(AppPaths.SettingsPath);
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
        BackupCountersLabel = BuildBackupCountersLabel(u);
        // Encrypting is local disk/CPU work; showing it as a network speed read like several Gbps.
        BackupSpeedLabel = u.Encrypting ? "Encrypting…" : u.BytesPerSecond > 0 ? FormatRate(u.BytesPerSecond) : "";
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
    /// <summary>
    /// macOS parity counter row (BackupUploadProgress.counterBreakdown):
    /// "Discovered N = Skipped N (bytes) + To upload N (bytes) · Uploaded N (bytes)", plus the
    /// macOS "N failed" counter and the remaining files/bytes ("N files, B left to upload").
    /// </summary>
    public static string BuildBackupCountersLabel(BackupSyncProgressUpdate u)
    {
        static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
        var discovered = u.FilesScanned > 0 ? u.FilesScanned : u.FilesSkipped + u.FilesTotal;
        var skippedBytes = Math.Max(0, u.BytesScanned - u.BytesTotal);
        var line = $"Discovered {N(discovered)} = Skipped {N(u.FilesSkipped)} ({FormatBytes(skippedBytes)})"
            + $" + To upload {N(u.FilesTotal)} ({FormatBytes(u.BytesTotal)})"
            + $" · Uploaded {N(u.FilesDone)} ({FormatBytes(u.BytesDone)})";
        if (u.WalkFinished && u.Phase != "scanning")
        {
            var remainingFiles = Math.Max(0, u.FilesTotal - u.FilesDone);
            var remainingBytes = Math.Max(0, u.BytesTotal - u.BytesDone);
            line += $" · Remaining {N(remainingFiles)} files, {FormatBytes(remainingBytes)}";
        }
        if (u.FilesFailed > 0)
            line += $" · {N(u.FilesFailed)} failed";
        return line;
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
    /// <summary>
    /// Error text including inner causes. .NET reports a failed request-body write only as
    /// "Error while copying content to a stream."; the connection reset, timeout or disk error is inside.
    /// </summary>
    public static string DescribeError(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e is not null; e = e is AggregateException agg && agg.InnerExceptions.Count == 1 ? agg.InnerExceptions[0] : e.InnerException)
        {
            var m = e.Message?.Trim();
            if (!string.IsNullOrEmpty(m) && !parts.Contains(m))
                parts.Add(m);
        }
        return parts.Count == 0 ? ex.GetType().Name : string.Join(" -> ", parts);
    }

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

    /// <summary>
    /// "List root" / "List recursive" (macOS VaultController.refreshListing): lists the selected
    /// unlocked vault with its open session, no passphrase prompt. Returns the listing text.
    /// </summary>
    public async Task<(string Text, string Summary)> ListSelectedVaultAsync(bool recursive, CancellationToken ct = default)
    {
        var c = Selected;
        var session = c.Session ?? throw new InvalidOperationException("Unlock this vault first.");
        List<string> entries;
        var truncated = false;
        if (recursive)
        {
            var all = await Task.Run(() => session.ListAsync("/", recursive: true, ct), ct).ConfigureAwait(true);
            truncated = all.Count > VaultListingFormatter.MaxRecursiveEntries;
            entries = all.Take(VaultListingFormatter.MaxRecursiveEntries).ToList();
        }
        else
        {
            entries = (await Task.Run(() => session.ListAsync("/", recursive: false, ct), ct).ConfigureAwait(true)).ToList();
        }
        var text = VaultListingFormatter.Format(session.Metadata, entries, recursive, truncated);
        var summary = VaultListingFormatter.Summary(recursive, entries.Count);
        AppendLog($"[{c.Name}] {summary}");
        return (text, summary);
    }

    /// <summary>Host/UI log sink (Explorer connect, soft CfAPI notes).</summary>
    public void LogLine(string line) => AppendLog(line);

    private void AppendLog(string line)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        _log.Append($"[{stamp}] {line}");
        AppLog.UiLine(line);
        OnPropertyChanged(nameof(Log));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public async ValueTask DisposeAsync()
    {
        StopConnectivityMonitor();
        CancelBackupSync();
        foreach (var c in _controllers.ToList())
            await c.DisposeAsync();
        if (_draft is not null) await _draft.DisposeAsync();
    }
}

public enum AddVaultMode { OpenExisting, CreateNew }

/// <summary>Everything the Add Vault window collects. Secrets stay in memory and in Credential Manager only.</summary>
public sealed record AddVaultRequest(
    AddVaultMode Mode,
    string? Name,
    VaultSettings Settings,
    string Password,
    string ConfirmPassword,
    string? SecretKey,
    bool SavePassword,
    bool RemoveFromPcWhenLocked);

/// <summary>IProgress that invokes the handler on the reporting thread (no UI marshaling).</summary>
public sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public InlineProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}
