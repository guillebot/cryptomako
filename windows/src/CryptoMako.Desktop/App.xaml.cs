using System.ComponentModel;
using CryptoMako.App;
using CryptoMako.Vault;
using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CryptoMako.Desktop;

public partial class App : Application
{
    private const int SmCxSmallIcon = 49;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    private MainViewModel? _vm;
    /// <summary>One soft CfAPI Explorer location per vault (multi-vault, 1.2.4).</summary>
    private readonly Dictionary<VaultController, ExplorerViewerController> _explorers = new();
    private readonly Dictionary<VaultController, bool> _lastUnlocked = new();
    /// <summary>Vaults whose lock-with-removal is running (the plain Lock scrub must not race it).</summary>
    private readonly HashSet<VaultController> _removing = new();
    private MainWindow? _mainWindow;
    private TaskbarIcon? _tray;
    private MenuFlyout? _trayMenu;
    private bool _isQuitting;
    private System.Drawing.Icon? _trayIcon;

    /// <summary>Single-instance guard owned by <see cref="Program"/> (null if the guard failed).</summary>
    internal static SingleInstanceGuard? SingleInstance { get; set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            System.Diagnostics.Debug.WriteLine(e.Exception);
            e.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _vm = new MainViewModel();
        AppLog.DebugEnabled = _vm.Preferences.DebugLogsEnabled;
        var asmVer = typeof(App).Assembly.GetName().Version?.ToString() ?? "?";
        AppLog.Info($"===== CryptoMako start: pid={Environment.ProcessId} version={asmVer} exe={Environment.ProcessPath} debugLogs={AppLog.DebugEnabled}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Error("unhandled exception" + (e.IsTerminating ? " (terminating)" : ""), e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Error("unobserved task exception", e.Exception); };
        _vm.LockRemovalHandler = HandleLockRemovalAsync;
        _mainWindow = new MainWindow(_vm);
        InstallTray();
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.VaultStateChanged += OnVaultStateChanged;
        RefreshTray();
        _mainWindow.Activate();
        StartSingleInstanceListener();
        // Launch cleanup unregisters + deletes leftover local copies (slow for a big mirrored tree):
        // run it off the UI thread, and only then start auto-connect so the two never race.
        _ = Task.Run(CleanUpRemovedVaultsAtLaunch).ContinueWith(
            _ => _vm!.InitializeConnectivityAsync(), TaskScheduler.Default).Unwrap();
    }

    /// <summary>Another launch happened: bring this instance's main window back (from minimized or behind).</summary>
    private void StartSingleInstanceListener()
    {
        var guard = SingleInstance;
        var window = _mainWindow;
        if (guard is null || window is null || !guard.IsPrimary) return;
        guard.StartActivationListener(() =>
            window.DispatcherQueue.TryEnqueue(() =>
            {
                try { window.RestoreFromTray(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("single-instance activate: " + ex); }
            }));
    }

    internal MainViewModel? ViewModel => _vm;
    internal bool IsQuitting => _isQuitting;

    internal ExplorerViewerController ExplorerFor(VaultController vault)
    {
        // Called from the UI thread and from thread-pool shell work (launch cleanup, lock scrub).
        lock (_explorers)
        {
            if (_explorers.TryGetValue(vault, out var e)) return e;
            e = new ExplorerViewerController(_vm!, vault);
            _explorers[vault] = e;
            return e;
        }
    }

    private bool TryGetExplorer(VaultController vault, out ExplorerViewerController explorer)
    {
        lock (_explorers) return _explorers.TryGetValue(vault, out explorer!);
    }

    /// <summary>
    /// Launch rule (macOS 1.2.3): a vault that starts locked with "Remove from this PC when locked"
    /// must not keep a local copy (quit or crash before removal finished).
    /// </summary>
    private void CleanUpRemovedVaultsAtLaunch()
    {
        if (_vm is null) return;
        foreach (var vault in _vm.VaultsToCleanAtLaunch(v => ExplorerFor(v).HasLocalCopy))
        {
            try
            {
                ExplorerFor(vault).RemoveLocation(null);
                _vm.LogLine($"[{vault.Name}] launch: removed leftover local copy (Remove from this PC when locked)");
            }
            catch (Exception ex)
            {
                _vm.LogLine($"[{vault.Name}] launch cleanup: " + ex.Message.Replace('\n', ' '));
            }
        }
    }

    // ---- tray --------------------------------------------------------------

    private void InstallTray()
    {
        _trayMenu = new MenuFlyout();
        _tray = new TaskbarIcon
        {
            ToolTipText = "CryptoMako",
            ContextFlyout = _trayMenu,
            // Right-click opens the menu; left-click / double-click bring the main window back.
            MenuActivation = H.NotifyIcon.Core.PopupActivationMode.RightClick,
        };

        // Unpackaged host: never use ms-appx:/// — missing packaged resource maps to
        // COM 0x80070002 (FILE_NOT_FOUND) and can tear down the process after Activate.
        // Unpackaged: load the .ico synchronously as a native icon. IconSource (BitmapImage) decodes
        // asynchronously, so ForceCreate() could register the tray icon before any image existed.
        try
        {
            var iconPath = TrayIconAssets.ResolveIconPath(AppContext.BaseDirectory);
            if (iconPath is not null)
            {
                var side = GetSystemMetrics(SmCxSmallIcon);
                var size = side > 0 ? new System.Drawing.Size(side, side) : new System.Drawing.Size(16, 16);
                _trayIcon = new System.Drawing.Icon(iconPath, size);
                _tray.Icon = _trayIcon;
            }
            else
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    _trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                    if (_trayIcon is not null) _tray.Icon = _trayIcon;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("tray icon: " + ex);
            _vm?.LogLine("tray icon: " + ex.Message.Replace('\n', ' '));
        }

        _tray.LeftClickCommand = new RelayCommand(ShowMainWindow);
        _tray.DoubleClickCommand = new RelayCommand(ShowMainWindow);
        try
        {
            _tray.ForceCreate();
            try
            {
                if (_tray.TrayIcon is { } core)
                {
                    if (core.Icon == IntPtr.Zero && _trayIcon is not null) core.UpdateIcon(_trayIcon.Handle);
                    core.Visibility = H.NotifyIcon.Core.IconVisibility.Visible;
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("tray visibility: " + ex); }
            _vm?.LogLine($"tray icon created={_tray.IsCreated} icon={(_tray.TrayIcon?.Icon ?? IntPtr.Zero) != IntPtr.Zero}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("tray ForceCreate: " + ex);
            _vm?.LogLine("tray icon failed: " + ex.Message.Replace('\n', ' '));
            try { _tray.Dispose(); } catch { /* ignore */ }
            _tray = null;
        }
    }

    /// <summary>Tray menu: per-vault Unlock / Lock / Open in Explorer (macOS menu-bar vault submenus), Lock All, Quit.</summary>
    private void RefreshTray()
    {
        if (_vm is null) return;
        if (_tray is not null)
            _tray.ToolTipText = "CryptoMako — " + _vm.StatusTrayLabel;
        if (_trayMenu is null) return;
        _trayMenu.Items.Clear();
        _trayMenu.Items.Add(MakeItem("Open CryptoMako", ShowMainWindow));
        _trayMenu.Items.Add(new MenuFlyoutSeparator());
        var vaults = _vm.Controllers.Count > 0 ? _vm.Controllers.ToList() : new List<VaultController> { _vm.Selected };
        if (vaults.Count == 1)
            AddVaultItems(_trayMenu.Items, vaults[0]);
        else
        {
            foreach (var v in vaults)
            {
                var sub = new MenuFlyoutSubItem { Text = $"{v.Name} — {v.StateLabel}" };
                AddVaultItems(sub.Items, v);
                _trayMenu.Items.Add(sub);
            }
            var lockAll = MakeItem("Lock All", () => _ = TrayLockAllAsync());
            lockAll.IsEnabled = _vm.UnlockedCount > 0;
            _trayMenu.Items.Add(lockAll);
        }
        _trayMenu.Items.Add(new MenuFlyoutSeparator());
        _trayMenu.Items.Add(new MenuFlyoutItem { Text = "Status: " + _vm.StatusTrayLabel, IsEnabled = false });
        _trayMenu.Items.Add(new MenuFlyoutItem { Text = "Probe: " + _vm.ProbeTrayLabel, IsEnabled = false });
        _trayMenu.Items.Add(new MenuFlyoutSeparator());
        _trayMenu.Items.Add(MakeItem("Quit", Quit));
    }

    private void AddVaultItems(IList<MenuFlyoutItemBase> items, VaultController v)
    {
        var unlock = MakeItem("Unlock", () => _ = TrayUnlockAsync(v));
        unlock.IsEnabled = !v.IsUnlocked && !v.Busy;
        var lockItem = MakeItem("Lock", () => _ = TrayLockAsync(v));
        lockItem.IsEnabled = v.IsUnlocked;
        var open = MakeItem("Open in Explorer", () => OpenExplorerSyncRoot(v));
        open.IsEnabled = v.IsExplorerViewerConnected;
        items.Add(unlock);
        items.Add(lockItem);
        items.Add(open);
        items.Add(MakeItem("Probe S3", () => _ = TrayProbeAsync(v)));
    }

    private static MenuFlyoutItem MakeItem(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.Status)
            or nameof(MainViewModel.LastProbe)
            or nameof(MainViewModel.IsUnlocked)
            or nameof(MainViewModel.Busy)
            or nameof(MainViewModel.StatusTrayLabel)
            or nameof(MainViewModel.ProbeTrayLabel)
            or nameof(MainViewModel.IsExplorerViewerConnected)
            or nameof(MainViewModel.ExplorerViewer)
            or nameof(MainViewModel.Controllers)
            or nameof(MainViewModel.Vaults))
        {
            _mainWindow?.DispatcherQueue.TryEnqueue(RefreshTray);
        }
    }

    /// <summary>
    /// Soft parity with macOS Finder: each vault binds its own CfAPI viewer after unlock. After Lock,
    /// scrub that vault's registration so Explorer never keeps a dead pin (0x8007016A); other vaults
    /// stay connected. Unlock re-registers + CfConnects.
    /// </summary>
    private void OnVaultStateChanged(object? sender, VaultController vault)
    {
        var now = vault.IsUnlocked;
        bool changed;
        lock (_lastUnlocked)
        {
            changed = !_lastUnlocked.TryGetValue(vault, out var was) || was != now;
            _lastUnlocked[vault] = now;
        }
        _mainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            RefreshTray();
            _mainWindow?.RefreshStatusStrip();
            if (!changed) return;
            if (now) _ = ConnectExplorerAfterUnlockAsync(vault);
            else ScrubExplorerAfterLock(vault);
        });
    }

    internal void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        _mainWindow.RestoreFromTray();
    }

    private async Task TrayUnlockAsync(VaultController v)
    {
        try { await v.UnlockAsync(null); }
        catch
        {
            // No saved passphrase etc.: show the window on that vault so the user can type it.
            if (_vm is not null && v.Profile is not null) await _vm.SelectVaultAsync(v.Id);
            ShowMainWindow();
        }
        RefreshTray();
    }

    private async Task TrayLockAsync(VaultController v)
    {
        try { if (_vm is not null) await _vm.LockVaultAsync(v.Profile is null ? null : v.Id); }
        catch (Exception ex) { _vm?.LogLine("lock: " + ex.Message); }
        RefreshTray();
    }

    private async Task TrayLockAllAsync()
    {
        try { if (_vm is not null) await _vm.LockAllAsync(); }
        catch (Exception ex) { _vm?.LogLine("lock all: " + ex.Message); }
        RefreshTray();
    }

    private async Task TrayProbeAsync(VaultController v)
    {
        try { await v.ProbeAsync(); }
        catch { /* logged */ }
        RefreshTray();
    }

    // ---- Explorer viewer per vault ---------------------------------------------------------

    /// <summary>Lock already disconnected the provider; unregister this vault's root so Explorer has no dead pin.</summary>
    internal void ScrubExplorerAfterLock(VaultController vault)
    {
        lock (_removing) { if (_removing.Contains(vault)) return; }
        if (!TryGetExplorer(vault, out var explorer)) return;
        // Off the UI thread: WinRT Unregister walks every placeholder under the sync root.
        // The controller stays in _explorers so its gate keeps serializing later connects.
        _ = Task.Run(() =>
        {
            try { explorer.Disconnect(); } catch { /* ignore */ }
            try
            {
                explorer.Shutdown();
                _vm?.LogLine($"[{vault.Name}] CfAPI Lock scrub: unregistered sync root (no dead Explorer pin)");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                _vm?.LogLine($"[{vault.Name}] CfAPI Lock scrub: " + ex.Message.Replace('\n', ' '));
            }
            _mainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                RefreshTray();
                _mainWindow?.RefreshStatusStrip();
            });
        });
    }

    internal async Task ConnectExplorerAfterUnlockAsync(VaultController vault)
    {
        if (_vm is null || !vault.IsUnlocked || vault.IsExplorerViewerConnected) return;
        try
        {
            await ExplorerFor(vault).ConnectAsync();
        }
        catch (PlatformNotSupportedException ex)
        {
            _vm.LogLine("CfAPI not available: " + ex.Message.Replace('\n', ' '));
        }
        catch (Exception ex)
        {
            // Soft CfAPI fail must NOT clear vault-unlocked (macOS soft Finder semantics).
            _vm.LogLine($"[{vault.Name}] CfAPI connect (soft): " + ex.Message.Replace('\n', ' '));
            System.Diagnostics.Debug.WriteLine(ex);
        }
        RefreshTray();
        _mainWindow?.DispatcherQueue.TryEnqueue(() => _mainWindow?.RefreshStatusStrip());
    }

    internal async Task ConnectExplorerManualAsync()
    {
        if (_vm is null) return;
        var vault = _vm.Selected;
        if (!vault.IsUnlocked)
            throw new InvalidOperationException("unlock vault first");
        await ExplorerFor(vault).ConnectAsync();
        RefreshTray();
        _mainWindow?.DispatcherQueue.TryEnqueue(() => _mainWindow?.RefreshStatusStrip());
    }

    /// <summary>Disconnect Explorer button: CfAPI disconnect + unregister off the UI thread with an 8 s timeout (never freezes the window).</summary>
    internal async Task<ExplorerDisconnectResult> DisconnectExplorerManualAsync()
    {
        if (_vm is null) return ExplorerDisconnectResult.NotConnected;
        var vault = _vm.Selected;
        var result = ExplorerDisconnectResult.NotConnected;
        if (TryGetExplorer(vault, out var explorer))
        {
            try
            {
                result = await explorer.ShutdownAsync();
                _vm.LogLine(result == ExplorerDisconnectResult.TimedOut
                    ? $"[{vault.Name}] CfAPI disconnect is taking long (still finishing in the background); sync root unregistered"
                    : $"[{vault.Name}] CfAPI Explorer disconnected + unregistered (no dead Explorer pin)");
            }
            catch (Exception ex)
            {
                _vm.LogLine("CfAPI disconnect scrub: " + ex.Message.Replace('\n', ' '));
                result = ExplorerDisconnectResult.Failed;
            }
        }
        RefreshTray();
        _mainWindow?.DispatcherQueue.TryEnqueue(() => _mainWindow?.RefreshStatusStrip());
        return result;
    }

    internal string SyncRootPathFor(VaultController vault) => ExplorerFor(vault).SyncRootPath;

    /// <summary>Open a vault's sync-root folder in File Explorer when connected.</summary>
    internal void OpenExplorerSyncRoot(VaultController? vault = null)
    {
        if (_vm is null) return;
        vault ??= _vm.Selected;
        if (!vault.IsExplorerViewerConnected)
        {
            _vm.LogLine("Explorer viewer not connected — unlock + Connect Explorer first");
            return;
        }
        ExplorerFor(vault).TryOpenSyncRootInExplorer();
    }

    // ---- Remove from this PC when locked (1.2.3 parity) --------------------------------------

    private async Task<LockRemovalOutcome> HandleLockRemovalAsync(VaultController vault, LockRemovalPurpose purpose)
    {
        var explorer = ExplorerFor(vault); // UI thread: the coordinator continues on the thread pool
        var session = vault.Session;
        lock (_removing) _removing.Add(vault);
        var coordinator = new LockRemovalCoordinator
        {
            WaitForPendingUploads = () => Task.Run(async () =>
            {
                // Uploads first (bounded 45 s, retrying failed ones), then a short settle for Explorer.
                var pending = await LockRemovalPolicy.WaitUntilIdleAsync(() =>
                {
                    if (explorer.PendingUploads > explorer.InFlightOnly()) explorer.RetryDirtyUploads();
                    return explorer.PendingUploads;
                }, LockRemovalPolicy.UploadWait, TimeSpan.FromSeconds(1));
                if (pending > 0) return pending;
                return await LockRemovalPolicy.WaitUntilIdleAsync(() => explorer.PendingUploads,
                    TimeSpan.FromSeconds(2));
            }),
            AskWhenPending = pending => _mainWindow is null
                ? Task.FromResult(LockRemovalChoice.LockKeepingOnPc)
                : _mainWindow.AskLockRemovalPendingAsync(vault.Name, pending, purpose),
            LockSession = () => vault.LockSessionAsync(),
            // Off the UI thread: removal disconnects CfAPI first, which can stall on pending callbacks.
            RemoveLocation = () => { var report = LockProgress.Current; return Task.Run(() => explorer.RemoveLocation(session, report)); },
            // Keep the controller (provider already released by RemoveLocation) so its gate keeps
            // serializing the next connect against any shell work still finishing.
            ClearCaches = () => Task.CompletedTask,
        };
        LockRemovalOutcome outcome;
        try { outcome = await coordinator.RunAsync(); }
        finally { lock (_removing) _removing.Remove(vault); }
        if (outcome.Kind is LockRemovalOutcomeKind.LockedRemovalFailed or LockRemovalOutcomeKind.LockedKeepingOnPc)
            _mainWindow?.DispatcherQueue.TryEnqueue(() => ScrubExplorerAfterLock(vault)); // plain disconnect / unregister
        if (outcome.PreservedAt is not null)
            _mainWindow?.DispatcherQueue.TryEnqueue(() => _mainWindow?.ShowPreservedNotice(vault.Name, outcome.PreservedAt));
        return outcome;
    }

    // ---- quit --------------------------------------------------------------

    internal void Quit() => _ = QuitAsync();

    private async Task QuitAsync()
    {
        if (_vm is null || _isQuitting) return;
        // Vaults with "Remove from this PC when locked" are locked and removed at quit (same prompt:
        // Keep Waiting / Quit Without Removing / Cancel Quit). Others keep today's behavior.
        foreach (var v in _vm.Controllers.ToList())
        {
            if (!LockRemovalPolicy.ShouldLockAtQuit(v.RemoveWhenLocked, v.IsUnlocked, ExplorerFor(v).HasLocalCopy))
                continue;
            bool ok;
            if (v.IsUnlocked)
                ok = await _vm.LockVaultAsync(v.Id, purpose: LockRemovalPurpose.Quit);
            else
            {
                try { await ExplorerFor(v).RemoveLocationAsync(null); } catch (Exception ex) { _vm.LogLine($"[{v.Name}] quit cleanup: {ex.Message}"); }
                ok = true;
            }
            if (!ok)
            {
                _vm.LogLine("Quit cancelled");
                return;
            }
        }
        _isQuitting = true;
        try { _tray?.Dispose(); } catch { /* ignore */ }
        _tray = null;
        await ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        try
        {
            if (_vm is not null)
                await _vm.DisposeAsync();
        }
        catch { /* ignore */ }
        List<ExplorerViewerController> explorers;
        lock (_explorers) explorers = _explorers.Values.ToList();
        foreach (var e in explorers)
        {
            try { await Task.Run(e.Dispose); } catch { /* ignore */ }
        }
        _explorers.Clear();
        _mainWindow?.CloseForQuit();
        Exit();
    }

    private sealed class RelayCommand : System.Windows.Input.ICommand
    {
        private readonly Action _action;
        public RelayCommand(Action action) => _action = action;
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _action();
#pragma warning disable CS0067
        public event EventHandler? CanExecuteChanged;
#pragma warning restore CS0067
    }
}
