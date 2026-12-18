using System.ComponentModel;
using CryptoMako.App;
using CryptoMako.Vault;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace CryptoMako.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppWindow _appWindow;
    private bool _forceClose;
    private bool _disconnectingExplorer;
    private IntPtr _hwnd;
    private bool _syncingUi;

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        _watchdog = new UiStallWatchdog(DispatcherQueue, Path.Combine(AppPaths.LocalDataDir, "ui-stalls.log"));

        // Custom chrome: AppTitleBar is the drag region (window movable by dragging top bar).
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hwnd = WindowNative.GetWindowHandle(this);
        _hwnd = hwnd;
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Title = "CryptoMako";
        _appWindow.Resize(new Windows.Graphics.SizeInt32(860, 680));
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
                _appWindow.SetIcon(iconPath);
        }
        catch { /* optional */ }
        try
        {
            // Keep system caption buttons visible over mica / custom title content.
            var tb = _appWindow.TitleBar;
            tb.ExtendsContentIntoTitleBar = true;
            tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            tb.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(32, 128, 128, 128);
            tb.ButtonPressedBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(48, 128, 128, 128);
        }
        catch { /* older builds / non-AppWindow title bar */ }

        // Always listed in the taskbar and Alt+Tab: the window is never hidden (X minimizes it).
        _appWindow.IsShownInSwitchers = MainWindowVisibilityPolicy.ShownInSwitchers;
        BackupSourcesList.SelectionChanged += (_, _) => { if (!_syncingUi) RefreshBackupDestinationPicker(); };
        _appWindow.Closing += OnAppWindowClosing;
        _appWindow.Changed += OnAppWindowChanged;

        LoadFromVm();
        PrefixBox.TextChanged += (_, _) => UpdateFieldWarnings();
        AccessKeyBox.TextChanged += (_, _) => UpdateFieldWarnings();
        BucketBox.TextChanged += (_, _) => UpdateFieldWarnings();
        UpdateFieldWarnings();
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.LockActivity.Changed += OnLockActivityChanged;
        RefreshStatusStrip();

        // Backup progress, log lines and other view-model changes arrive from worker threads.
        // Nothing is applied per event: events only mark a coalescer dirty, and a 100 ms timer
        // applies the newest state at most 10 times a second.
        _backupUiTimer = DispatcherQueue.CreateTimer();
        _backupUiTimer.Interval = TimeSpan.FromMilliseconds(100);
        _backupUiTimer.IsRepeating = true;
        _backupUiTimer.Tick += (_, _) => FlushBackupUi();
        _backupUiTimer.Start();

        // Tab switches render from cached view-model state; the hidden log view is not rewritten.
        MainPivot.SelectionChanged += OnMainPivotSelectionChanged;
        _logView.SetVisible(IsLogTabShowing(), _vm.LogVersion);

        // Context tag only: activating the window (alt-tab back) never triggers a refresh.
        Activated += (_, args) =>
        {
            _watchdog.Context = args.WindowActivationState == WindowActivationState.Deactivated
                ? "deactivated"
                : "activated";
        };

        _watchdog.Start();
        _watchdog.Context = "idle";
    }

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _backupUiTimer;
    private readonly UiUpdateCoalescer _progressUpdates = new();
    // The log view is redrawn at most twice a second; progress stays at 10/s.
    private readonly UiUpdateCoalescer _logUpdates = new(TimeSpan.FromMilliseconds(500));
    private readonly UiUpdateCoalescer _fullUpdates = new();
    private readonly LogViewCache _logView = new();
    private readonly UiStallWatchdog _watchdog;
    private string _backupSourcesSignature = "";
    private TextBlock? _activeSourceProgressText;

    private void UpdateActiveSourceProgressText()
    {
        if (_activeSourceProgressText is null || !_vm.IsBackupSyncRunning) return;
        var phase = string.IsNullOrEmpty(_vm.BackupProgressLabel) ? "Syncing…" : _vm.BackupProgressLabel;
        if (_activeSourceProgressText.Text != phase)
            _activeSourceProgressText.Text = phase;
    }

    private bool IsLogTabShowing() =>
        MainPivot.SelectedItem is not PivotItem item || string.Equals(item.Header?.ToString(), "Vault", StringComparison.Ordinal);

    private void FlushBackupUi()
    {
        if (_progressUpdates.TryBeginApply())
        {
            _watchdog.Track("backup-progress-ui", () =>
            {
                RefreshBackupProgressUi();
                RefreshCommandEnablement();
            });
        }
        if (_logUpdates.TryBeginApply())
            _watchdog.Track("log-ui", RenderLogIfNeeded);
        if (_fullUpdates.TryBeginApply())
            _watchdog.Track("status-refresh", RefreshStatusStrip);
    }

    /// <summary>Rewrites the log view from the cached view-model log only if it is showing and changed.</summary>
    private void RenderLogIfNeeded()
    {
        var v = _vm.LogVersion;
        if (!_logView.NeedsRender(v)) return;
        _logView.MarkRendered(v);
        LogBox.Text = _vm.LogTail();
    }

    private void OnMainPivotSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var header = (MainPivot.SelectedItem as PivotItem)?.Header?.ToString() ?? "?";
        _watchdog.Track("tab-switch:" + header, () =>
        {
            // Render from cached state only; no reload, no re-enumeration, no storage access.
            _logView.SetVisible(IsLogTabShowing(), _vm.LogVersion);
            RenderLogIfNeeded();
            if (_progressUpdates.HasPending && _progressUpdates.TryBeginApply())
            {
                RefreshBackupProgressUi();
                RefreshCommandEnablement();
            }
        });
        _watchdog.Context = "idle tab=" + header;
    }

    internal void RefreshStatusStrip()
    {
        // Show that a saved password exists without revealing it: Unlock with the box empty uses it.
        var pwPlaceholder = _vm.HasSavedPassword(_vm.Selected)
            ? MainViewModel.SavedPasswordPlaceholder
            : "Cryptomator vault password";
        if (PasswordBox.PlaceholderText != pwPlaceholder)
            PasswordBox.PlaceholderText = pwPlaceholder;
        if (_syncingUi) return;
        StatusBarText.Text = _vm.Status;
        RemoteHintText.Text = _vm.RemoteChangeHint;
        BackupRemoteHintText.Text = _vm.RemoteChangeHint;
        RenderLogIfNeeded();
        RefreshBackupSourcesListUi();
        RefreshBackupOverlapBanner();
        StorageModeText.Text = _vm.Settings.StorageMode;

        SetLamp(LampDns, _vm.LastProbe?.Dns ?? ProbeLamp.Unknown);
        SetLamp(LampTcp, _vm.LastProbe?.Tcp ?? ProbeLamp.Unknown);
        SetLamp(LampHttps, _vm.LastProbe?.Https ?? ProbeLamp.Unknown);
        var tlsDetail = _vm.LastProbe?.HttpsDetail;
        ToolTipService.SetToolTip(LampHttps, string.IsNullOrWhiteSpace(tlsDetail)
            ? "TLS handshake with the S3 endpoint (green as soon as TLS is OK)"
            : tlsDetail);
        SetLamp(LampList, _vm.LastProbe?.List ?? ProbeLamp.Unknown);
        var listDetail = _vm.LastProbe is { List: ProbeLamp.Fail } lp && !string.IsNullOrWhiteSpace(lp.Detail)
            ? lp.Detail
            : "ListObjects on vault prefix (encrypted Cryptomator names)";
        ToolTipService.SetToolTip(LampList, listDetail);
        // Cleartext list capability: green when vault session is unlocked (plaintext names).
        SetLamp(LampUnlocked, _vm.IsUnlocked ? ProbeLamp.Ok : ProbeLamp.Unknown);

        // Compact vault state lives in the top-bar StatusBarText (no large badges).
        RefreshVaultStatusText();
        var lockText = _vm.LockActivity.Text;
        VaultStateText.Text = !string.IsNullOrEmpty(lockText)
            ? $"{_vm.ActiveVaultName}: {lockText}"
            : _vm.VaultProfiles.Count == 0
            ? "No vault saved yet: use Add Vault… (or Save settings for vault #1)"
            : $"{_vm.ActiveVaultName}: {_vm.Selected.StateLabel}   ({_vm.StatusTrayLabel})";

        SetLamp(LampExplorer, _vm.IsExplorerViewerConnected ? ProbeLamp.Ok : ProbeLamp.Unknown);
        ExplorerPathLink.Content = _vm.IsExplorerViewerConnected
            ? ("Open " + AppPaths.SyncRootPathFor(_vm.ActiveVault))
            : "Open sync root";

        // Vault / Explorer / Sync command enablement (mutual exclusive pairs + Sync needs unlock).
        RefreshCommandEnablement();

        RefreshBackupProgressUi();
    }


    /// <summary>
    /// Grey inactive Vault/Explorer actions from live unlock + CfAPI connected state.
    /// Unlock/Lock and Connect Explorer/Disconnect Explorer are mutual exclusives;
    /// Sync stays disabled while locked. Updated from RefreshStatusStrip on every
    /// unlock/lock/connect/disconnect/auto-reconnect PropertyChanged.
    /// </summary>
    private void RefreshCommandEnablement()
    {
        var unlocked = _vm.IsUnlocked;
        var explorer = _vm.IsExplorerViewerConnected;

        var locking = _vm.LockActivity.IsLocking;
        UnlockButton.IsEnabled = !unlocked && !locking;
        LockButton.IsEnabled = unlocked && !locking;
        LockButton.Content = locking ? "Locking…" : "Lock";
        LockAllButton.Content = locking ? "Locking…" : "Lock All";

        // Connect needs an unlocked vault and an idle (disconnected) viewer.
        ConnectExplorerButton.IsEnabled = unlocked && !explorer;
        DisconnectExplorerButton.IsEnabled = explorer && !_disconnectingExplorer;

        LockAllButton.IsEnabled = _vm.UnlockedCount > 0 && !locking;
        // Backup sources go to their own destination vault: Sync needs at least one unlocked vault.
        SyncNowButton.IsEnabled = _vm.AnyUnlocked && !_vm.IsBackupSyncRunning;
        CancelBackupSyncButton.Visibility = _vm.IsBackupSyncRunning ? Visibility.Visible : Visibility.Collapsed;
        CancelBackupSyncButton.IsEnabled = _vm.IsBackupSyncRunning;

        var syncRunning = _vm.IsBackupSyncRunning;
        RemoveSelectedBackupSourceButton.IsEnabled = !syncRunning;
        ClearBackupSourcesButton.IsEnabled = !syncRunning;
        AddSmbShareButton.IsEnabled = !syncRunning;
        AddBackupSourceButton.IsEnabled = !syncRunning;

        ExplorerPathLink.IsEnabled = explorer;
        ListRootButton.IsEnabled = unlocked;
        ListRecursiveButton.IsEnabled = unlocked;
        RefreshTransferModeUi();
    }

    /// <summary>Lock progress arrives from worker threads: apply it on the UI thread right away.</summary>
    private void OnLockActivityChanged()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshLockUi();
        else DispatcherQueue.TryEnqueue(RefreshLockUi);
    }

    private void RefreshLockUi()
    {
        RefreshCommandEnablement();
        RefreshVaultStatusText();
    }

    private void RefreshVaultStatusText()
    {
        // While a Lock runs, the status line shows what the lock is doing ("Locking… …").
        var locking = _vm.LockActivity.Text;
        if (!string.IsNullOrEmpty(locking))
        {
            StatusBarText.Text = locking;
            VaultStateText.Text = $"{_vm.ActiveVaultName}: {locking}";
            return;
        }
        // StatusBarText already shows _vm.Status; prefix a short vault/explorer cue when helpful.
        var core = _vm.Status ?? "";
        if (_vm.Busy && !core.Contains("busy", StringComparison.OrdinalIgnoreCase))
            StatusBarText.Text = "busy — " + core;
        else
            StatusBarText.Text = core;
    }

    private void RefreshBackupProgressUi()
    {
        var visible = _vm.IsBackupSyncRunning
                      || !string.IsNullOrEmpty(_vm.BackupPhase)
                      || _vm.BackupProgressPercent > 0;
        BackupProgressPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        BackupProgressBar.Value = _vm.BackupProgressPercent;
        BackupProgressLabelText.Text = string.IsNullOrEmpty(_vm.BackupProgressLabel)
            ? (_vm.IsBackupSyncRunning ? "Syncing..." : "")
            : _vm.BackupProgressLabel;
        BackupCountersText.Text = _vm.BackupCountersLabel ?? "";
        BackupSpeedText.Text = string.IsNullOrEmpty(_vm.BackupSpeedLabel) ? "" : ("Speed: " + _vm.BackupSpeedLabel);
        BackupEtaText.Text = _vm.BackupEtaLabel ?? "";
        BackupCurrentPathText.Text = _vm.BackupCurrentPath ?? "";
        if (_vm.BackupPhase is "done" or "cancelled" or "error")
        {
            // Keep panel visible with final status; hide after next idle refresh if cleared.
        }
    }

    private static void SetLamp(Microsoft.UI.Xaml.Shapes.Ellipse lamp, ProbeLamp state)
    {
        lamp.Fill = new SolidColorBrush(state switch
        {
            ProbeLamp.Ok => Color.FromArgb(255, 40, 180, 90),
            ProbeLamp.Fail => Color.FromArgb(255, 220, 60, 60),
            ProbeLamp.Skip => Color.FromArgb(255, 140, 140, 140),
            _ => Color.FromArgb(255, 100, 100, 100),
        });
    }

    // ---- vault profiles ------------------------------------------------------

    private void RefreshVaultPicker()
    {
        var wasSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            VaultPicker.Items.Clear();
            foreach (var p in _vm.VaultProfiles)
                VaultPicker.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
            var activeId = _vm.ActiveVault?.Id;
            VaultPicker.SelectedIndex = _vm.VaultProfiles.ToList().FindIndex(p => p.Id == activeId);
            VaultPicker.PlaceholderText = _vm.VaultProfiles.Count == 0 ? "Save settings to add vault #1" : "";
            ExplorerNameHintText.Text = ExplorerVaultNaming.Hint(ExplorerVaultNaming.LabelFor(_vm.ActiveVault));
        }
        finally
        {
            _syncingUi = wasSyncing;
        }
    }

    private async void OnVaultPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || VaultPicker.SelectedItem is not ComboBoxItem { Tag: string id }) return;
        try
        {
            await _vm.SelectVaultAsync(id);
            LoadFromVm();
            UiNote($"Vault: {_vm.ActiveVaultName}");
        }
        catch (Exception ex)
        {
            UiNote(ex.Message);
            RefreshVaultPicker();
        }
    }

    private async Task<string?> AskTextAsync(string title, string help, string initial, string primary)
    {
        var box = new TextBox { Text = initial, PlaceholderText = "letters, numbers, spaces, - _ . ( )", MaxLength = VaultProfilesStore.MaxNameLength };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text ?? "" : null;
    }

    private async void OnRenameVault(object sender, RoutedEventArgs e)
    {
        if (_vm.ActiveVault is not { } active) { UiNote("No vault yet."); return; }
        try
        {
            var name = await AskTextAsync("Rename vault", "1–40 characters, unique ignoring case and spaces.", active.Name, "Rename");
            if (name is null) return;
            _vm.RenameVault(active.Id, name);
            RefreshVaultPicker();
        }
        catch (Exception ex)
        {
            UiNote(ex.Message);
        }
    }

    private async void OnRemoveVault(object sender, RoutedEventArgs e)
    {
        if (_vm.ActiveVault is not { } active) { UiNote("No vault yet."); return; }
        var dialog = new ContentDialog
        {
            Title = $"Remove \"{active.Name}\"?",
            Content = new TextBlock
            {
                Text = "CryptoMako forgets this vault and its saved password and secret key. Nothing on the storage is deleted; you can add the vault again later.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await _vm.RemoveVaultAsync(active.Id);
            LoadFromVm();
        }
        catch (Exception ex)
        {
            UiNote(ex.Message);
        }
    }

    private void LoadFromVm()
    {
        _syncingUi = true;
        try
        {
            RefreshVaultPicker();
            LocalVaultPathBox.Text = _vm.Settings.LocalVaultPath ?? "";
            EndpointBox.Text = _vm.Settings.Endpoint ?? "";
            RegionBox.Text = _vm.Settings.Region ?? "";
            BucketBox.Text = _vm.Settings.Bucket ?? "";
            PrefixBox.Text = _vm.Settings.Prefix ?? "";
            AccessKeyBox.Text = _vm.Settings.AccessKey ?? "";
            PathStyleCheck.IsChecked = _vm.Settings.PathStyle;
            AutoReconnectCheck.IsChecked = _vm.Settings.AutoReconnect;
            RemoveWhenLockedCheck.IsChecked = _vm.ActiveVault?.RemoveFromMacWhenLocked == true;
            RemoveWhenLockedCheck.IsEnabled = _vm.ActiveVault is not null;
            SecretKeyBox.Password = "";
            BackupSourceBox.Text = _vm.BackupSource ?? "";
            VaultFolderBox.Text = _vm.VaultFolder ?? "";

            ProxyModeBox.Text = _vm.Preferences.ProxyMode ?? "";
            ProxyHostBox.Text = _vm.Preferences.ProxyHost ?? "";
            ProxyPortBox.Text = _vm.Preferences.ProxyPort.ToString();
            ProxyUserBox.Text = _vm.Preferences.ProxyUsername ?? "";
            LimitUploadCheck.IsChecked = _vm.Preferences.LimitSyncUploadBandwidth;
            UploadCapBox.Text = _vm.Preferences.SyncUploadCapMbps.ToString();
            WorkersSBox.Text = _vm.Preferences.SyncSmallPutConcurrency.ToString();
            WorkersMBox.Text = _vm.Preferences.SyncMediumPutConcurrency.ToString();
            WorkersLBox.Text = _vm.Preferences.SyncLargePutConcurrency.ToString();
            DebugLogsCheck.IsChecked = _vm.Preferences.DebugLogsEnabled;
            LogPathText.Text = AppLog.LogPath ?? "";
            ApplyTransferModeRadios(_vm.BackupTransferMode);
        }
        finally
        {
            _syncingUi = false;
        }
        ApplyStorageModeUi();
        ApplyProxyModeUi();
        RefreshStatusStrip();
    }

    private void PushToVm()
    {
        // Mirror proxy radios into the hidden ProxyModeBox before reading prefs.
        if (ProxyCustomRadio?.IsChecked == true)
            ProxyModeBox.Text = "custom";
        else if (ProxyOffRadio?.IsChecked == true)
            ProxyModeBox.Text = "direct";
        else if (ProxySystemRadio?.IsChecked == true)
            ProxyModeBox.Text = "system";

        _vm.Settings.LocalVaultPath = LocalVaultPathBox.Text ?? "";
        _vm.Settings.Endpoint = EndpointBox.Text ?? "";
        _vm.Settings.Region = RegionBox.Text ?? "";
        _vm.Settings.Bucket = BucketBox.Text ?? "";
        _vm.Settings.Prefix = PrefixBox.Text ?? "";
        _vm.Settings.AccessKey = AccessKeyBox.Text ?? "";
        _vm.Settings.PathStyle = PathStyleCheck.IsChecked == true;
        _vm.Settings.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        _vm.BackupSource = BackupSourceBox.Text ?? "";
        _vm.VaultFolder = VaultFolderBox.Text ?? "";

        _vm.Preferences.ProxyMode = ProxyModeBox.Text ?? "";
        _vm.Preferences.ProxyHost = ProxyHostBox.Text ?? "";
        if (int.TryParse(ProxyPortBox.Text, out var port))
            _vm.Preferences.ProxyPort = port;
        _vm.Preferences.ProxyUsername = ProxyUserBox.Text ?? "";
        if (TransferModeSyncRadio?.IsChecked == true || SettingsTransferModeSyncRadio?.IsChecked == true)
            _vm.BackupTransferMode = AppPreferences.BackupTransferModeSync;
        else
            _vm.BackupTransferMode = AppPreferences.BackupTransferModeBackup;
        _vm.Preferences.LimitSyncUploadBandwidth = LimitUploadCheck.IsChecked == true;
        _vm.Preferences.DebugLogsEnabled = DebugLogsCheck.IsChecked == true;
        AppLog.DebugEnabled = _vm.Preferences.DebugLogsEnabled;
        if (double.TryParse(UploadCapBox.Text, out var mbps))
            _vm.Preferences.SyncUploadCapMbps = mbps;
        if (int.TryParse(WorkersSBox.Text, out var s))
            _vm.Preferences.SyncSmallPutConcurrency = s;
        if (int.TryParse(WorkersMBox.Text, out var m))
            _vm.Preferences.SyncMediumPutConcurrency = m;
        if (int.TryParse(WorkersLBox.Text, out var l))
            _vm.Preferences.SyncLargePutConcurrency = l;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Backup Sync posts progress and one log line per file. Never enqueue UI work per
        // event: just flag it; the 200 ms timer applies the newest state (about 5 updates/s).
        var name = e.PropertyName ?? "";
        if (IsBackupProgressProperty(name))
        {
            _progressUpdates.MarkDirty();
            return;
        }
        if (name == nameof(MainViewModel.Log))
        {
            _logUpdates.MarkDirty();
            return;
        }

        // Everything else (status, lamps, vault state) is coalesced too: at most 10 refreshes/s.
        _fullUpdates.MarkDirty();
    }

    private static bool IsBackupProgressProperty(string name) =>
        name is nameof(MainViewModel.BackupPhase)
            or nameof(MainViewModel.BackupProgressLabel)
            or nameof(MainViewModel.BackupProgressPercent)
            or nameof(MainViewModel.BackupFilesDone)
            or nameof(MainViewModel.BackupFilesTotal)
            or nameof(MainViewModel.BackupBytesDone)
            or nameof(MainViewModel.BackupBytesTotal)
            or nameof(MainViewModel.BackupBytesPerSecond)
            or nameof(MainViewModel.BackupCurrentPath)
            or nameof(MainViewModel.BackupSpeedLabel)
            or nameof(MainViewModel.BackupEtaLabel)
            or nameof(MainViewModel.IsBackupProgressVisible)
            or nameof(MainViewModel.IsBackupSyncRunning)
            or nameof(MainViewModel.Busy);

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        var quitting = Application.Current is App { IsQuitting: true };
        if (MainWindowVisibilityPolicy.OnCloseRequested(quitting, _forceClose) == MainWindowCloseAction.Close) return;
        // X keeps the app running but never hides the window: minimize it to the taskbar instead.
        args.Cancel = true;
        MinimizeToTaskbar();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // Minimized stays minimized on the taskbar (never hidden).
    }

    private void MinimizeToTaskbar()
    {
        try
        {
            if (_appWindow.Presenter is OverlappedPresenter op)
                op.Minimize();
            else
                ShowWindow(_hwnd, SwMinimize);
        }
        catch { /* ignore */ }
    }

    /// <summary>Tray click, "Open CryptoMako", or a second launch: show, un-minimize and foreground the window.</summary>
    internal void RestoreFromTray()
    {
        try
        {
            _appWindow.Show();
            if (_appWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Minimized)
                op.Restore();
            if (_hwnd != IntPtr.Zero)
            {
                if (IsIconic(_hwnd)) ShowWindow(_hwnd, SwRestore);
                else if (!IsWindowVisible(_hwnd)) ShowWindow(_hwnd, SwShow);
            }
            Activate();
            if (_hwnd != IntPtr.Zero)
            {
                SetForegroundWindow(_hwnd);
                // Foreground lock fallback: briefly mark topmost so the window comes to the front.
                if (GetForegroundWindow() != _hwnd)
                {
                    SetWindowPos(_hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
                    SetWindowPos(_hwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
                    SetForegroundWindow(_hwnd);
                }
            }
        }
        catch { Activate(); }
    }

    private const int SwShow = 5;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    internal void CloseForQuit()
    {
        _forceClose = true;
        try { Close(); } catch { /* ignore */ }
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        _vm.Password = PasswordBox.Password ?? "";
    }

    private void OnModeLocal(object sender, RoutedEventArgs e)
    {
        PushToVm();
        _vm.Settings.StorageMode = "local";
        _vm.SaveSettings();
        StorageModeText.Text = _vm.Settings.StorageMode;
        ApplyStorageModeUi();
        UiNote("Storage mode: local");
    }

    private void OnModeS3(object sender, RoutedEventArgs e)
    {
        PushToVm();
        _vm.Settings.StorageMode = "s3";
        _vm.SaveSettings();
        StorageModeText.Text = _vm.Settings.StorageMode;
        ApplyStorageModeUi();
        UiNote("Storage mode: s3");
    }

    private async void OnSaveSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            PushToVm();
            _vm.SaveSettings();
            // Endpoint/settings change: refresh lamps immediately (monitor continues ~20s).
            await _vm.ProbeAsync();
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private async void OnAutoReconnectClick(object sender, RoutedEventArgs e)
    {
        try
        {
            PushToVm();
            await _vm.OnAutoReconnectChangedAsync();
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnSavePassword(object sender, RoutedEventArgs e)
    {
        try
        {
            _vm.Password = PasswordBox.Password ?? "";
            _vm.SavePasswordToStore();
            PasswordBox.Password = "";
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private async void OnUnlock(object sender, RoutedEventArgs e)
    {
        try
        {
            PushToVm();
            _vm.Password = PasswordBox.Password ?? "";
            await _vm.UnlockAsync();
            PasswordBox.Password = "";
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private async void OnLock(object sender, RoutedEventArgs e)
    {
        try { await _vm.LockAsync(); }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnListRoot(object sender, RoutedEventArgs e) => _ = ListSelectedVaultAsync(recursive: false);

    private void OnListRecursive(object sender, RoutedEventArgs e) => _ = ListSelectedVaultAsync(recursive: true);

    private async Task ListSelectedVaultAsync(bool recursive)
    {
        ListRootButton.IsEnabled = false;
        ListRecursiveButton.IsEnabled = false;
        try
        {
            var (text, summary) = await _vm.ListSelectedVaultAsync(recursive);
            ListingBox.Text = text;
            ListingBox.Visibility = Visibility.Visible;
            ListingCountText.Text = summary;
        }
        catch (Exception ex)
        {
            ListingCountText.Text = "List failed: " + ex.Message;
            _vm.LogLine("List failed: " + ex.Message);
        }
        finally
        {
            RefreshCommandEnablement();
        }
    }

    private async void OnProbe(object sender, RoutedEventArgs e)
    {
        try
        {
            PushToVm();
            await _vm.ProbeAsync();
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private async void OnSync(object sender, RoutedEventArgs e)
    {
        try
        {
            // Button is disabled while every vault is locked; keep a safe no-op if click still fires.
            if (!_vm.AnyUnlocked)
                return;
            PushToVm();
            if (_vm.BackupSources.Sources.Count == 0
                && (string.IsNullOrWhiteSpace(_vm.BackupSource) || !Directory.Exists(_vm.BackupSource)))
                throw new InvalidOperationException("add a backup source (Backup tab) before " + _vm.TransferRunAllLabel);
            UiNote(_vm.TransferRunAllLabel + " starting (" + _vm.BackupTransferMode + ").");
            await _vm.SyncAsync();
            UiNote(_vm.Status);
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex, backupHint: true); }
    }

    private async void OnSyncSource(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_vm.IsBackupSyncRunning)
                return;
            if (sender is not Button { Tag: string sourceId } || string.IsNullOrEmpty(sourceId))
                return;
            var source = _vm.BackupSources.Sources.FirstOrDefault(s => s.Id == sourceId);
            if (source is null || !IsDestinationUnlocked(source))
                return;
            PushToVm();
            UiNote(_vm.TransferRunVerb + " starting for one source (" + _vm.BackupTransferMode + ").");
            await _vm.SyncAsync(sourceId);
            UiNote(_vm.Status);
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex, backupHint: true); }
    }

    private void OnCancelBackupSync(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_vm.IsBackupSyncRunning)
                return;
            _vm.CancelBackupSync();
            UiNote("Backup Sync cancel requested.");
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex, backupHint: true); }
    }

    private void OnTransferModeClick(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var sync = ReferenceEquals(sender, TransferModeSyncRadio)
            || ReferenceEquals(sender, SettingsTransferModeSyncRadio)
            || (sender is RadioButton rb && string.Equals(rb.Content?.ToString(), "Sync", StringComparison.Ordinal));
        var mode = sync
            ? AppPreferences.BackupTransferModeSync
            : AppPreferences.BackupTransferModeBackup;
        _vm.BackupTransferMode = mode;
        ApplyTransferModeRadios(mode);
        try { _vm.SaveSettings(); }
        catch (Exception ex) { VmLog(ex); }
        RefreshTransferModeUi();
    }

    private void ApplyTransferModeRadios(string mode)
    {
        var sync = AppPreferences.NormalizeBackupTransferMode(mode) == AppPreferences.BackupTransferModeSync;
        var prev = _syncingUi;
        _syncingUi = true;
        try
        {
            if (TransferModeBackupRadio is not null) TransferModeBackupRadio.IsChecked = !sync;
            if (TransferModeSyncRadio is not null) TransferModeSyncRadio.IsChecked = sync;
            if (SettingsTransferModeBackupRadio is not null) SettingsTransferModeBackupRadio.IsChecked = !sync;
            if (SettingsTransferModeSyncRadio is not null) SettingsTransferModeSyncRadio.IsChecked = sync;
        }
        finally { _syncingUi = prev; }
    }

    private void RefreshTransferModeUi()
    {
        if (SyncNowButton is not null)
            SyncNowButton.Content = _vm.TransferRunAllLabel;
        RefreshBackupSourcesListUi();
        if (TransferModeHelpText is not null)
            TransferModeHelpText.Text = _vm.TransferModeHelp;
        if (SettingsTransferModeHelpText is not null)
        {
            SettingsTransferModeHelpText.Text = _vm.IsSyncTransferMode
                ? "Sync: copy/update, then delete vault ciphertext under Backups/<folder>/ missing from the local source. Never deletes the local source. Prefs key backupTransferMode."
                : "Backup (default): copy/update source to vault. Never deletes the local source. Does not remove vault files missing from source. Prefs key backupTransferMode.";
        }
    }

    private async void OnBrowseBackupSource(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                BackupSourceBox.Text = folder.Path;
                _vm.BackupSource = folder.Path;
            }
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnAddBackupSource(object sender, RoutedEventArgs e)
    {
        try
        {
            PushToVm();
            if (string.IsNullOrWhiteSpace(_vm.BackupSource))
                throw new InvalidOperationException("source path required");
            var warn = _vm.AddBackupSource(_vm.BackupSource, string.IsNullOrWhiteSpace(_vm.VaultFolder) ? null : _vm.VaultFolder);
            RefreshStatusStrip();
            if (!string.IsNullOrEmpty(warn))
                UiNote(warn);
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private async void OnAddSmbShare(object sender, RoutedEventArgs e)
    {
        try
        {
            var urlBox = new TextBox
            {
                PlaceholderText = "smb://server/share/optional/path or \\\\server\\share\\path",
                Text = "smb://",
                Margin = new Thickness(0, 0, 0, 8),
            };
            var userBox = new TextBox
            {
                PlaceholderText = "Username (optional)",
                Margin = new Thickness(0, 0, 0, 8),
            };
            var passBox = new PasswordBox
            {
                PlaceholderText = "Password",
                Margin = new Thickness(0, 0, 0, 8),
            };
            var help = new TextBlock
            {
                Text = "CryptoMako uses Windows networking (WNetAddConnection2 / durable UNC, no drive letter). Password is stored in Credential Manager only; the share is remounted on demand before Sync.",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8,
                Margin = new Thickness(0, 0, 0, 12),
            };
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(help);
            panel.Children.Add(urlBox);
            panel.Children.Add(userBox);
            panel.Children.Add(passBox);

            var dialog = new ContentDialog
            {
                Title = "Add SMB share",
                Content = panel,
                PrimaryButtonText = "Mount & add",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot,
            };

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
                return;

            var url = urlBox.Text ?? "";
            var user = userBox.Text;
            var pass = passBox.Password ?? "";
            passBox.Password = "";
            if (string.IsNullOrWhiteSpace(url))
            {
                UiNote("SMB URL required.");
                return;
            }

            PushToVm();
            var warn = _vm.AddSMBShare(
                url,
                user,
                pass,
                string.IsNullOrWhiteSpace(_vm.VaultFolder) ? null : _vm.VaultFolder);
            RefreshStatusStrip();
            UiNote(string.IsNullOrEmpty(warn)
                ? "Added SMB share."
                : warn);
        }
        catch (Exception ex) { VmLog(ex, backupHint: true); }
    }

    private void OnRemoveBackupSource(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_vm.IsBackupSyncRunning)
                return;
            string? id = null;
            if (sender is Button { Tag: string taggedId })
                id = taggedId;
            else
                id = SelectedBackupSourceId();
            if (id is null)
            {
                UiNote("Select a backup source to remove.");
                return;
            }
            _vm.RemoveBackupSource(id);
            RefreshStatusStrip();
            UiNote("Removed backup source.");
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnClearBackupSources(object sender, RoutedEventArgs e)
    {
        try
        {
            foreach (var id in _vm.BackupSources.Sources.Select(s => s.Id).ToList())
                _vm.RemoveBackupSource(id);
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex); }
    }

    /// <summary>Everything RefreshBackupSourcesListUi renders; if unchanged, the rows are kept.</summary>
    private string BackupSourcesSignature(string? selectedId)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(_vm.TransferRunVerb).Append('|').Append(_vm.IsBackupSyncRunning).Append('|')
          .Append(_vm.IsSyncTransferMode).Append('|').Append(selectedId).Append('|')
          .Append(_vm.BackupCurrentSourceName).Append('|');
        // The live progress label is not part of the signature: it changes constantly during a
        // backup, and rebuilding every row for it stalled the UI thread. It is updated in place.
        sb.Append('|');
        foreach (var s in _vm.BackupSources.Sources)
        {
            sb.Append(s.Id).Append(';').Append(s.VaultFolderName).Append(';').Append(s.Path).Append(';')
              .Append(s.IsSMB).Append(';').Append(s.DisplayLocation).Append(';')
              .Append(s.LastFullSyncAt?.UtcTicks ?? 0).Append(';').Append(_vm.DestinationLabel(s)).Append(';')
              .Append(IsDestinationUnlocked(s)).Append('\n');
        }
        foreach (var c in _vm.Controllers)
            sb.Append(c.Id).Append('=').Append(c.IsUnlocked).Append(';');
        return sb.ToString();
    }

    private void RefreshBackupOverlapBanner()
    {
        var warn = _vm.BackupOverlapWarning ?? "";
        BackupOverlapBannerText.Text = warn;
        BackupOverlapBannerText.Visibility = string.IsNullOrEmpty(warn)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void RefreshBackupSourcesListUi()
    {
        var selectedId = SelectedBackupSourceId();
        var signature = BackupSourcesSignature(selectedId);
        if (signature == _backupSourcesSignature && BackupSourcesList.Items.Count == _vm.BackupSources.Sources.Count)
        {
            UpdateActiveSourceProgressText();
            return;
        }
        _backupSourcesSignature = signature;
        _activeSourceProgressText = null;
        var runVerb = _vm.TransferRunVerb;
        var syncRunning = _vm.IsBackupSyncRunning;
        var wasSyncingList = _syncingUi;
        _syncingUi = true;
        try { BackupSourcesList.Items.Clear(); } finally { _syncingUi = wasSyncingList; }
        foreach (var s in _vm.BackupSources.Sources)
        {
            var isActive = syncRunning
                           && string.Equals(_vm.BackupCurrentSourceName, s.VaultFolderName, StringComparison.Ordinal);
            var row = new Grid
            {
                ColumnSpacing = 8,
                Padding = new Thickness(0, 4, 0, 4),
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2 };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            titleRow.Children.Add(new TextBlock
            {
                Text = s.VaultFolderName,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (s.LastFullSyncAt is { } at)
            {
                var check = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 16, 124, 16)),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ToolTipService.SetToolTip(check, "Last full sync " + FormatFullSyncAgo(at));
                AutomationProperties.SetName(check, "Fully synced");
                titleRow.Children.Add(check);
            }
            if (s.IsSMB)
            {
                var badge = new TextBlock
                {
                    Text = "SMB",
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 103, 192)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 0, 0),
                };
                titleRow.Children.Add(badge);
            }
            info.Children.Add(titleRow);

            var loc = s.IsSMB ? s.DisplayLocation : s.Path;
            info.Children.Add(new TextBlock
            {
                Text = loc,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
            });
            if (s.IsSMB && !string.Equals(s.Path, s.DisplayLocation, StringComparison.Ordinal))
            {
                info.Children.Add(new TextBlock
                {
                    Text = s.Path,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                    Opacity = 0.55,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            info.Children.Add(new TextBlock
            {
                Text = $"→ Backups/{s.VaultFolderName}/   {_vm.DestinationLabel(s)}",
                FontSize = 11,
                Opacity = 0.55,
            });
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            if (isActive)
            {
                var active = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 120,
                };
                active.Children.Add(new ProgressRing
                {
                    Width = 16,
                    Height = 16,
                    IsActive = true,
                });
                var phase = string.IsNullOrEmpty(_vm.BackupProgressLabel)
                    ? "Syncing…"
                    : _vm.BackupProgressLabel;
                var phaseText = new TextBlock
                {
                    Text = phase,
                    FontSize = 12,
                    Opacity = 0.75,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 180,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                _activeSourceProgressText = phaseText;
                active.Children.Add(phaseText);
                Grid.SetColumn(active, 1);
                row.Children.Add(active);
            }
            else
            {
                var runButton = new Button
                {
                    Content = runVerb,
                    Tag = s.Id,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = IsDestinationUnlocked(s) && !syncRunning,
                };
                runButton.Click += OnSyncSource;
                ToolTipService.SetToolTip(runButton, _vm.IsSyncTransferMode
                    ? $"Sync this folder into Backups/{s.VaultFolderName}/ (puts + delete vault-only files under that folder)"
                    : $"Backup this folder into Backups/{s.VaultFolderName}/ (put/update only; no vault deletes)");
                Grid.SetColumn(runButton, 1);
                row.Children.Add(runButton);
            }

            var removeButton = new Button
            {
                Content = "−",
                Tag = s.Id,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !syncRunning,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 16,
                Padding = new Thickness(8, 0, 8, 0),
            };
            removeButton.Click += OnRemoveBackupSource;
            ToolTipService.SetToolTip(removeButton, "Remove this backup source");
            Grid.SetColumn(removeButton, 2);
            row.Children.Add(removeButton);

            var item = new ListBoxItem
            {
                Content = row,
                Tag = s.Id,
            };

            BackupSourcesList.Items.Add(item);
            if (selectedId is not null && selectedId == s.Id)
                BackupSourcesList.SelectedItem = item;
        }
        RefreshBackupDestinationPicker();
    }

    private string? SelectedBackupSourceId() =>
        BackupSourcesList.SelectedItem is ListBoxItem { Tag: string id } ? id : null;

    /// <summary>Relative “ago” text for the full-sync tick tooltip (Mac RelativeDateTimeFormatter parity).</summary>
    private static string FormatFullSyncAgo(DateTimeOffset at, DateTimeOffset? now = null)
    {
        var n = now ?? DateTimeOffset.Now;
        var span = n - at;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalSeconds < 45) return "just now";
        if (span.TotalMinutes < 1.5) return "1 minute ago";
        if (span.TotalMinutes < 60) return $"{(int)Math.Round(span.TotalMinutes)} minutes ago";
        if (span.TotalHours < 1.5) return "1 hour ago";
        if (span.TotalHours < 24) return $"{(int)Math.Round(span.TotalHours)} hours ago";
        if (span.TotalDays < 1.5) return "1 day ago";
        if (span.TotalDays < 30) return $"{(int)Math.Round(span.TotalDays)} days ago";
        return at.ToLocalTime().ToString("g");
    }

    private async void OnConnectExplorer(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Application.Current is not App app)
                throw new InvalidOperationException("Desktop App host not ready");
            if (!_vm.IsUnlocked)
                throw new InvalidOperationException("unlock vault first — Connect Explorer needs an unlocked vault");
            UiNote("Connecting CfAPI Explorer viewer…");
            await app.ConnectExplorerManualAsync();
            UiNote(_vm.IsExplorerViewerConnected
                ? "Explorer viewer connected"
                : "Explorer connect finished (see log)");
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private async void OnDisconnectExplorer(object sender, RoutedEventArgs e)
    {
        if (_disconnectingExplorer) return;
        _disconnectingExplorer = true;
        DisconnectExplorerButton.IsEnabled = false;
        try
        {
            if (Application.Current is not App app)
                throw new InvalidOperationException("Desktop App host not ready");
            UiNote("Disconnecting CfAPI Explorer viewer…");
            var result = await app.DisconnectExplorerManualAsync();
            UiNote(result == ExplorerDisconnectResult.TimedOut
                ? "Explorer disconnect is taking long — finishing in the background"
                : "Explorer viewer disconnected");
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex); }
        finally
        {
            _disconnectingExplorer = false;
            RefreshCommandEnablement();
        }
    }


    private void OnOpenExplorerPath(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Application.Current is not App app)
                throw new InvalidOperationException("Desktop App host not ready");
            if (!_vm.IsExplorerViewerConnected)
                throw new InvalidOperationException("Explorer viewer not connected — unlock + Connect Explorer first");
            app.OpenExplorerSyncRoot();
            UiNote("Opened sync root in Explorer");
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnProxyModeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ProxyOffRadio.IsChecked == true)
                ProxyModeBox.Text = "direct";
            else if (ProxyCustomRadio.IsChecked == true)
                ProxyModeBox.Text = "custom";
            else
                ProxyModeBox.Text = "system";
            ApplyProxyModeUi();
            if (!_syncingUi)
            {
                PushToVm();
                _vm.SaveSettings();
                UiNote("Proxy mode: " + ProxyModeBox.Text);
            }
        }
        catch (Exception ex) { VmLog(ex); }
    }

    /// <summary>Non-blocking hints when the prefix looks like an access key ID or the access key ID is the bucket name.</summary>
    private void UpdateFieldWarnings()
    {
        static void Show(TextBlock target, string? text)
        {
            target.Text = text ?? "";
            target.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        }
        Show(PrefixWarningText, S3FieldChecks.PrefixWarning(PrefixBox.Text));
        Show(AccessKeyWarningText, S3FieldChecks.AccessKeyWarning(AccessKeyBox.Text, BucketBox.Text));
    }

    private void ApplyStorageModeUi()
    {
        var local = string.Equals(_vm.Settings.StorageMode, "local", StringComparison.OrdinalIgnoreCase);
        ModeLocalRadio.IsChecked = local;
        ModeS3Radio.IsChecked = !local;
        StorageModeText.Text = local
            ? "Active: Local folder (storageMode=local)"
            : "Active: S3 / remote (storageMode=s3)";
        SetEnabled(LocalPathLabel, LocalVaultPathBox, local);
        SetEnabled(EndpointLabel, EndpointBox, !local);
        SetEnabled(RegionLabel, RegionBox, !local);
        SetEnabled(BucketLabel, BucketBox, !local);
        SetEnabled(PrefixLabel, PrefixBox, !local);
        SetEnabled(AccessKeyLabel, AccessKeyBox, !local);
        SetEnabled(SecretKeyLabel, SecretKeyBox, !local);
        SaveSecretKeyButton.IsEnabled = !local;
        PathStyleCheck.IsEnabled = !local;
        // Probe is S3-oriented; leave enabled so local users can still click and get a clear error.
    }

    private void ApplyProxyModeUi()
    {
        var mode = (ProxyModeBox.Text ?? _vm.Preferences.ProxyMode ?? "system").Trim().ToLowerInvariant();
        _syncingUi = true;
        try
        {
            ProxyOffRadio.IsChecked = mode == "direct";
            ProxySystemRadio.IsChecked = mode is not ("direct" or "custom");
            ProxyCustomRadio.IsChecked = mode == "custom";
            ProxyModeBox.Text = mode is "direct" or "custom" ? mode : "system";
            ProxyCustomPanel.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _syncingUi = false; }
    }

    private static void SetEnabled(UIElement label, Control field, bool enabled)
    {
        field.IsEnabled = enabled;
        if (label is FrameworkElement fe)
            fe.Opacity = enabled ? 1.0 : 0.45;
    }

    private void UiNote(string message)
    {
        var clean = message.Replace('\n', ' ');
        _vm.LogLine(clean);
        StatusBarText.Text = clean;
        BackupRemoteHintText.Text = "";
        RemoteHintText.Text = "";
        RefreshStatusStrip();
        // Keep the note visible in the status strip even if Status is unchanged.
        StatusBarText.Text = clean;
    }

    private void VmLog(Exception ex, bool backupHint = false)
    {
        System.Diagnostics.Debug.WriteLine(ex);
        // Readable S3 errors (AccessDenied, SignatureDoesNotMatch, InvalidAccessKeyId, NoSuchBucket, clock skew).
        var msg = (_vm.Settings.IsLocal ? ex.Message : S3ErrorExplainer.HumanReadable(ex, _vm.Settings.Bucket)).Replace('\n', ' ');
        _vm.LogLine(msg);
        try { RefreshStatusStrip(); } catch { /* ignore */ }
        StatusBarText.Text = msg;
        if (backupHint)
            BackupRemoteHintText.Text = msg;
        else
            RemoteHintText.Text = msg;
    }


    private void OnDebugLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var on = DebugLogsCheck.IsChecked == true;
            _vm.Preferences.DebugLogsEnabled = on;
            AppLog.DebugEnabled = on;
            _vm.SavePreferencesOnly();
            _vm.LogLine("Debug logs " + (on ? "enabled" : "disabled") + " (" + AppLog.LogPath + ")");
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnOpenLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = AppLog.LogDirectory;
            if (dir is null) return;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) { VmLog(ex); }
    }
}
