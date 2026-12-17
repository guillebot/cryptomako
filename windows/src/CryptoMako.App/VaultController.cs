using System.ComponentModel;
using System.Runtime.CompilerServices;
using CryptoMako.S3;
using CryptoMako.Vault;

namespace CryptoMako.App;

/// <summary>
/// One vault's live state (macOS VaultController parity, 1.0.24+): its own session, status, probe
/// lamps, auto connect / reconnect monitor, remote-change fingerprint and Explorer viewer binding.
/// Several controllers can be unlocked at once; each vault gets its own Explorer location.
/// <see cref="Profile"/> is null only before vault #1 exists (settings.json, legacy secret accounts).
/// </summary>
public sealed class VaultController : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly ISecretStore _secrets;
    private readonly Func<AppPreferences> _preferences;
    private readonly Action<string> _log;
    private VaultSession? _session;
    private string _status = "locked";
    private bool _busy;
    private S3ProbeResult? _probe;
    private CancellationTokenSource? _monitorCts;
    private bool _userWantsUnlocked;
    private bool? _lastReachable;
    private IExplorerViewer? _explorerViewer;
    private string? _vaultMetadataFingerprint;
    private bool _remoteChanged;
    private int _probeInFlight;
    private readonly SemaphoreSlim _unlockGate = new(1, 1);

    public VaultController(VaultProfile? profile, VaultSettings settings, ISecretStore secrets,
        Func<AppPreferences> preferences, Action<string> log)
    {
        Profile = profile;
        Settings = settings;
        _secrets = secrets;
        _preferences = preferences;
        _log = log;
    }

    public VaultProfile? Profile { get; internal set; }
    public VaultSettings Settings { get; internal set; }
    public string Id => Profile?.Id ?? "";
    public string Name => Profile?.Name ?? VaultProfilesStore.LegacyVaultName;

    /// <summary>Cloud Files account / sync-root id suffix ("default" for vault #1 so its Explorer location is unchanged).</summary>
    public string SyncRootAccount => Profile?.SyncRootAccount ?? "default";

    /// <summary>Explorer display name: "CryptoMako - Name" for every vault, vault #1 included (plain "CryptoMako" only when vault #1 has no name); finderName if set, prefix never doubled.</summary>
    public string ExplorerDisplayName => ExplorerVaultNaming.LabelFor(Profile);

    public bool RemoveWhenLocked => Profile?.RemoveFromMacWhenLocked == true;

    public string? Secret(string baseAccount) => VaultSecrets.Get(_secrets, baseAccount, Profile);

    public VaultSession? Session => _session;
    public bool IsUnlocked => _session is not null;
    public bool UserWantsUnlocked => _userWantsUnlocked;

    public string Status
    {
        get => _status;
        internal set { if (_status != value) { _status = value; OnPropertyChanged(); } }
    }

    public bool Busy
    {
        get => _busy;
        private set { if (_busy != value) { _busy = value; OnPropertyChanged(); } }
    }

    public S3ProbeResult? LastProbe
    {
        get => _probe;
        private set { _probe = value; OnPropertyChanged(); }
    }

    public bool RemoteChanged
    {
        get => _remoteChanged;
        private set { if (_remoteChanged != value) { _remoteChanged = value; OnPropertyChanged(); } }
    }

    public IExplorerViewer? ExplorerViewer
    {
        get => _explorerViewer;
        private set
        {
            if (!ReferenceEquals(_explorerViewer, value))
            {
                _explorerViewer = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsExplorerViewerConnected));
            }
        }
    }

    public bool IsExplorerViewerConnected => _explorerViewer?.IsConnected == true;

    /// <summary>Short card / picker line: "Name — unlocked" etc.</summary>
    public string StateLabel => Busy ? "working…" : IsUnlocked ? (IsExplorerViewerConnected ? "unlocked · in Explorer" : "unlocked") : "locked";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Log(string line) => _log(Profile is null ? line : $"[{Name}] {line}");

    public void BindExplorerViewer(IExplorerViewer? viewer)
    {
        ExplorerViewer = viewer;
        Log(viewer is null ? "CfAPI viewer cleared" : viewer.IsConnected ? "CfAPI viewer bound (connected)" : "CfAPI viewer bound");
    }

    /// <summary>Disconnect soft CfAPI viewer if connected, then clear the binding.</summary>
    public void DisconnectExplorerViewer()
    {
        var viewer = _explorerViewer;
        if (viewer is null) return;
        try
        {
            if (viewer.IsConnected)
            {
                viewer.Disconnect();
                Log("CfAPI viewer disconnected");
            }
        }
        catch (Exception ex)
        {
            Log("CfAPI disconnect: " + ex.Message.Replace('\n', ' '));
        }
        finally
        {
            if (ReferenceEquals(_explorerViewer, viewer))
                ExplorerViewer = null;
        }
    }

    /// <summary>Opens the vault's object store with this vault's saved S3 secret (also used while locked).</summary>
    public IObjectStore OpenStore()
    {
        if (Settings.IsLocal)
        {
            if (string.IsNullOrWhiteSpace(Settings.LocalVaultPath))
                throw new InvalidOperationException("localVaultPath required");
            return new DirectoryObjectStore(Path.GetFullPath(Settings.LocalVaultPath));
        }
        var secretKey = Secret(SecretAccounts.SecretKey)
            ?? throw new InvalidOperationException("No secret key saved for this vault (CRYPTOMAKO_SECRET_KEY).");
        return OpenS3Store(Settings, secretKey, _preferences(), _secrets.GetSecret(SecretAccounts.ProxyPassword));
    }

    public static S3ObjectStore OpenS3Store(VaultSettings settings, string secretKey, AppPreferences prefs, string? proxyPassword)
    {
        var s3 = S3Settings.From(settings.Endpoint, settings.Region, settings.Bucket, settings.AccessKey, secretKey, settings.PathStyle);
        var http = S3ObjectStore.CreateHttpClient(prefs, proxyPassword);
        return new S3ObjectStore(s3, http, ownsHttpClient: true);
    }

    public async Task UnlockAsync(string? password, CancellationToken ct = default)
    {
        await _unlockGate.WaitAsync(ct).ConfigureAwait(false);
        Busy = true;
        try
        {
            await LockSessionAsync(clearWantUnlocked: false).ConfigureAwait(false);
            var pass = string.IsNullOrEmpty(password) ? Secret(SecretAccounts.Password) : password;
            if (string.IsNullOrEmpty(pass))
                throw new InvalidOperationException("vault password required");

            if (Settings.IsLocal)
            {
                if (string.IsNullOrWhiteSpace(Settings.LocalVaultPath))
                    throw new InvalidOperationException("localVaultPath required");
                _session = VaultSession.UnlockLocal(Settings.LocalVaultPath, pass);
            }
            else
            {
                var store = OpenStore();
                try
                {
                    _session = await VaultSession.UnlockAsync(store, Settings.NormalizedPrefix, pass, ct: ct).ConfigureAwait(false);
                }
                catch
                {
                    (store as IDisposable)?.Dispose();
                    throw;
                }
            }

            _userWantsUnlocked = true;
            Status = $"unlocked format={_session.Metadata.Format} {_session.RootPath}";
            OnPropertyChanged(nameof(IsUnlocked));
            OnPropertyChanged(nameof(StateLabel));
            Log(Status);
            await CaptureVaultMetadataFingerprintAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Status = "locked";
            var bucket = Settings.IsLocal ? null : Settings.Bucket;
            Log("unlock failed: " + S3ErrorExplainer.HumanReadable(ex, bucket).Replace('\n', ' '));
            throw;
        }
        finally
        {
            Busy = false;
            OnPropertyChanged(nameof(StateLabel));
            _unlockGate.Release();
        }
    }

    /// <summary>How long Lock / Disconnect Explorer waits for CfDisconnectSyncRoot before carrying on.</summary>
    public TimeSpan ExplorerDisconnectTimeout { get; set; } = ExplorerDisconnect.DefaultTimeout;

    /// <summary>Disconnects the bound viewer (called on a thread-pool thread).</summary>
    private void DisconnectBoundViewer(IExplorerViewer viewer)
    {
        try
        {
            if (viewer.IsConnected)
            {
                viewer.Disconnect();
                Log("CfAPI viewer disconnected");
            }
        }
        catch (Exception ex)
        {
            Log("CfAPI disconnect: " + ex.Message.Replace('\n', ' '));
        }
    }

    /// <summary>
    /// Disconnect the soft CfAPI viewer off the caller's thread, waiting at most
    /// <see cref="ExplorerDisconnectTimeout"/>. A stalled CfDisconnectSyncRoot no longer freezes the UI;
    /// the binding is cleared either way and a late disconnect finishes in the background.
    /// </summary>
    public async Task<ExplorerDisconnectResult> DisconnectExplorerViewerAsync(TimeSpan? timeout = null)
    {
        var viewer = _explorerViewer;
        if (viewer is null) return ExplorerDisconnectResult.NotConnected;
        ExplorerDisconnectResult result;
        if (!viewer.IsConnected)
            result = ExplorerDisconnectResult.NotConnected;
        else
        {
            result = await ExplorerDisconnect.RunAsync(() => DisconnectBoundViewer(viewer), timeout ?? ExplorerDisconnectTimeout)
                .ConfigureAwait(false);
            if (result == ExplorerDisconnectResult.TimedOut)
                Log($"CfAPI disconnect still running after {(timeout ?? ExplorerDisconnectTimeout).TotalSeconds:0} s; continuing without waiting");
        }
        if (ReferenceEquals(_explorerViewer, viewer))
            ExplorerViewer = null;
        return result;
    }

    /// <summary>Lock High for this vault: disconnect the Explorer viewer, drop the session. Never wipes saved secrets.</summary>
    public async Task LockSessionAsync(bool clearWantUnlocked = true)
    {
        await DisconnectExplorerViewerAsync().ConfigureAwait(false);
        var had = _session is not null;
        _session?.Dispose();
        _session = null;
        _vaultMetadataFingerprint = null;
        RemoteChanged = false;
        if (clearWantUnlocked)
            _userWantsUnlocked = false;
        Status = "locked";
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(StateLabel));
        if (had) Log("locked");
    }

    // ---- connectivity / automatic connect --------------------------------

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
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log("connectivity monitor: " + ex.Message.Replace('\n', ' '));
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

    /// <summary>Launch hook: start monitor; if autoReconnect, try unlock once.</summary>
    public async Task InitializeConnectivityAsync(CancellationToken ct = default)
    {
        StartConnectivityMonitor();
        if (Settings.AutoReconnect)
        {
            _userWantsUnlocked = true;
            await AttemptAutoUnlockAsync("launch", ct).ConfigureAwait(false);
        }
    }

    public async Task OnAutoReconnectChangedAsync(CancellationToken ct = default)
    {
        if (Settings.AutoReconnect)
        {
            _userWantsUnlocked = true;
            await AttemptAutoUnlockAsync("preference", ct).ConfigureAwait(false);
        }
        StartConnectivityMonitor();
    }

    private async Task ProbeEndpointOnceAsync(CancellationToken ct)
    {
        if (Settings.IsLocal)
        {
            _lastReachable = null;
            return;
        }
        if (Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0)
            return;
        try
        {
            S3ProbeResult result;
            try
            {
                result = await S3Probe.ProbeAsync(Settings, Secret(SecretAccounts.SecretKey), _preferences(),
                    _secrets.GetSecret(SecretAccounts.ProxyPassword), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new S3ProbeResult
                {
                    Dns = ProbeLamp.Fail, Tcp = ProbeLamp.Fail, Https = ProbeLamp.Fail, List = ProbeLamp.Fail,
                    Detail = ex.Message,
                };
            }
            LastProbe = result;
            var ok = result.Tcp == ProbeLamp.Ok && result.Https is not ProbeLamp.Fail && result.Dns is not ProbeLamp.Fail;
            var previous = _lastReachable;
            _lastReachable = ok;
            if (ok)
            {
                if (previous == false)
                {
                    Log("S3 endpoint reachable again");
                    await AttemptAutoUnlockAsync("reconnect", ct).ConfigureAwait(false);
                }
            }
            else if (previous != false)
            {
                Log("No connectivity to S3 endpoint — check VPN or internet");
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
        if (!Settings.AutoReconnect || !_userWantsUnlocked || IsUnlocked || Busy)
            return;
        if (!Settings.IsLocal && _lastReachable == false)
            return;
        if (string.IsNullOrEmpty(Secret(SecretAccounts.Password)))
        {
            Status = "locked";
            Log("Automatic unlock skipped — no passphrase in Credential Manager");
            return;
        }
        if (Settings.IsLocal)
        {
            if (string.IsNullOrWhiteSpace(Settings.LocalVaultPath))
            {
                Status = "locked";
                Log("Automatic unlock skipped — localVaultPath not set");
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(Settings.Endpoint) || string.IsNullOrWhiteSpace(Settings.Bucket)
                 || string.IsNullOrEmpty(Secret(SecretAccounts.SecretKey)))
        {
            Status = "locked";
            Log("Automatic unlock skipped — S3 settings or CRYPTOMAKO_SECRET_KEY incomplete");
            return;
        }
        Log(reason == "reconnect" ? "Reconnecting to vault…" : "Automatic unlock…");
        try { await UnlockAsync(null, ct).ConfigureAwait(false); }
        catch { /* UnlockAsync logged; stays locked */ }
    }

    public async Task ProbeAsync(CancellationToken ct = default)
    {
        Busy = true;
        try
        {
            LastProbe = await S3Probe.ProbeAsync(Settings, Secret(SecretAccounts.SecretKey), _preferences(),
                _secrets.GetSecret(SecretAccounts.ProxyPassword), ct).ConfigureAwait(false);
            Log($"probe dns={LastProbe.Dns} tcp={LastProbe.Tcp} https={LastProbe.Https} list={LastProbe.List} {LastProbe.Detail}");
            if (IsUnlocked)
                await CheckRemoteChangeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Busy = false;
        }
    }

    private async Task CaptureVaultMetadataFingerprintAsync(CancellationToken ct)
    {
        if (_session is null) return;
        try
        {
            _vaultMetadataFingerprint = await _session.GetVaultMetadataFingerprintAsync(ct).ConfigureAwait(false);
            RemoteChanged = false;
        }
        catch (Exception ex)
        {
            Log("vault metadata fingerprint: " + ex.Message.Replace('\n', ' '));
        }
    }

    /// <summary>Read-only ETag/size check; surfaces remount/refresh hint. No merge.</summary>
    public async Task CheckRemoteChangeAsync(CancellationToken ct = default)
    {
        if (_session is null || _vaultMetadataFingerprint is null) return;
        try
        {
            var now = await _session.GetVaultMetadataFingerprintAsync(ct).ConfigureAwait(false);
            if (!string.Equals(now, _vaultMetadataFingerprint, StringComparison.Ordinal) && !RemoteChanged)
            {
                RemoteChanged = true;
                Log("remote changed — remount/refresh");
                if (!Status.Contains("remote changed", StringComparison.OrdinalIgnoreCase))
                    Status = "remote changed — remount/refresh";
            }
        }
        catch (Exception ex)
        {
            Log("remote-change probe: " + ex.Message.Replace('\n', ' '));
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public async ValueTask DisposeAsync()
    {
        StopConnectivityMonitor();
        await LockSessionAsync().ConfigureAwait(false);
    }
}
