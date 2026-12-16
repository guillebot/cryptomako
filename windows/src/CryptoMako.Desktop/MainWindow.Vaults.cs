using System.Diagnostics;
using CryptoMako.App;
using CryptoMako.Vault;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace CryptoMako.Desktop;

/// <summary>Multi-vault UI (macOS 1.2.x parity): Add Vault window, key backup, Lock All, removal prompts, destinations.</summary>
public sealed partial class MainWindow
{
    private const double FieldLabelWidth = 200;

    // ---- Add Vault window ------------------------------------------------------------------

    private async void OnAddVault(object sender, RoutedEventArgs e)
    {
        try
        {
            PushToVm();
            var draft = AddVaultDraft.Load(AppPaths.AddVaultDraftPath)
                        ?? (_vm.VaultProfiles.Count == 0 ? AddVaultDraft.FromSettings(_vm.Settings) : new AddVaultDraft());
            await ShowAddVaultDialogAsync(draft);
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private static TextBlock WarningText() => new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
        Foreground = new SolidColorBrush(Color.FromArgb(255, 200, 90, 0)),
        MaxWidth = 420,
    };

    private static void SetWarning(TextBlock target, string? text)
    {
        target.Text = text ?? "";
        target.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>One input per row: label on the left, the input, a short hint underneath, and an optional warning.</summary>
    private static StackPanel FieldRow(string label, string hint, UIElement field, UIElement? extra = null, TextBlock? warning = null)
    {
        var input = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        input.Children.Add(field);
        if (extra is not null) input.Children.Add(extra);
        var column = new StackPanel { Spacing = 2 };
        column.Children.Add(input);
        column.Children.Add(new TextBlock { Text = hint, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        if (warning is not null) column.Children.Add(warning);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock { Text = label, Width = FieldLabelWidth, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 0, 0) });
        row.Children.Add(column);
        return row;
    }

    private static StackPanel Row(string label, params UIElement[] fields)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock { Text = label, Width = FieldLabelWidth, VerticalAlignment = VerticalAlignment.Center });
        foreach (var f in fields) row.Children.Add(f);
        return row;
    }

    private async Task ShowAddVaultDialogAsync(AddVaultDraft draft)
    {
        var openRadio = new RadioButton { Content = "Open existing vault", GroupName = "AddVaultMode", IsChecked = !draft.CreateNew };
        var createRadio = new RadioButton { Content = "Create New Vault", GroupName = "AddVaultMode", IsChecked = draft.CreateNew };
        var nameBox = new TextBox { Width = 260, Text = draft.Name, PlaceholderText = "defaults to the bucket", MaxLength = VaultProfilesStore.MaxNameLength };
        var storageBox = new ComboBox { Width = 260 };
        storageBox.Items.Add("S3 / remote object store");
        storageBox.Items.Add("Local folder");
        storageBox.SelectedIndex = string.Equals(draft.StorageMode, "local", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var localPathBox = new TextBox { Width = 300, Text = draft.LocalVaultPath, PlaceholderText = "vault folder on this PC" };
        var browseButton = new Button { Content = "Browse…" };
        var endpointBox = new TextBox { Width = 300, Text = draft.Endpoint, PlaceholderText = "https://s3.example.com:9000" };
        var regionBox = new TextBox { Width = 120, Text = draft.Region, PlaceholderText = "us-east-1" };
        var bucketBox = new TextBox { Width = 172, Text = draft.Bucket, PlaceholderText = "my-bucket" };
        var prefixBox = new TextBox { Width = 300, Text = draft.Prefix, PlaceholderText = "(leave empty)" };
        var accessKeyBox = new TextBox { Width = 300, Text = draft.AccessKey, PlaceholderText = "e.g. AKIA… / 20 characters" };
        var secretKeyBox = new PasswordBox { Width = 300, PlaceholderText = "secret access key" };
        var pathStyleCheck = new CheckBox { Content = "path-style", IsChecked = draft.PathStyle };
        var passwordBox = new PasswordBox { Width = 300, PlaceholderText = "Cryptomator vault password" };
        var confirmBox = new PasswordBox { Width = 300, PlaceholderText = "type the password again" };
        var savePasswordCheck = new CheckBox { Content = "Save password in Credential Manager", IsChecked = true };
        var autoReconnectCheck = new CheckBox { Content = "Automatic connect / reconnect", IsChecked = draft.AutoReconnect };
        var removeCheck = new CheckBox { Content = "Remove from this PC when locked", IsChecked = draft.RemoveFromPcWhenLocked };
        var warning = new TextBlock
        {
            Text = "There is no way to recover this password. If you forget it, the files in this vault are lost for good. "
                   + "Keep it in a password manager, and after creating the vault use Back Up Vault Key… to save a copy of its key files.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 200, 90, 0)),
            MaxWidth = 480,
        };
        var errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 60, 60)),
            MaxWidth = 480,
        };

        var localRow = FieldRow("Local path", "Folder on this PC that holds the vault", localPathBox, browseButton);
        var endpointRow = FieldRow("Endpoint URL", "Server address including the port (TrueNAS S3 uses port 9000)", endpointBox);
        var regionRow = FieldRow("Region", "Usually us-east-1", regionBox);
        var bucketRow = FieldRow("Bucket", "The bucket name on the server", bucketBox);
        var prefixWarning = WarningText();
        var prefixRow = FieldRow("Folder in bucket (prefix)", "Only if the vault lives in a subfolder. Usually empty.", prefixBox, null, prefixWarning);
        var accessKeyWarning = WarningText();
        var accessKeyRow = FieldRow("Access key ID", "Like a username for S3. Not the bucket name.", accessKeyBox, null, accessKeyWarning);
        var secretRow = FieldRow("Secret access key", "Like a password for S3. Stored in Credential Manager, never in settings.", secretKeyBox);
        void RefreshWarnings()
        {
            SetWarning(prefixWarning, S3FieldChecks.PrefixWarning(prefixBox.Text));
            SetWarning(accessKeyWarning, S3FieldChecks.AccessKeyWarning(accessKeyBox.Text, bucketBox.Text));
        }
        prefixBox.TextChanged += (_, _) => RefreshWarnings();
        accessKeyBox.TextChanged += (_, _) => RefreshWarnings();
        bucketBox.TextChanged += (_, _) => RefreshWarnings();
        RefreshWarnings();
        var pathStyleRow = Row("", pathStyleCheck);
        var confirmRow = FieldRow("Confirm vault password", "Type the same Cryptomator vault password again", confirmBox);

        var panel = new StackPanel { Spacing = 8, MinWidth = 500 };
        var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20 };
        modeRow.Children.Add(openRadio);
        modeRow.Children.Add(createRadio);
        panel.Children.Add(modeRow);
        panel.Children.Add(Row("Name", nameBox));
        var explorerNameHint = new TextBlock { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(FieldLabelWidth + 8, 0, 0, 0) };
        void RefreshExplorerNameHint() => explorerNameHint.Text = ExplorerVaultNaming.HintForNewVault(
            nameBox.Text, storageBox.SelectedIndex == 1 ? System.IO.Path.GetFileName((localPathBox.Text ?? "").TrimEnd('\\', '/')) : bucketBox.Text);
        nameBox.TextChanged += (_, _) => RefreshExplorerNameHint();
        bucketBox.TextChanged += (_, _) => RefreshExplorerNameHint();
        localPathBox.TextChanged += (_, _) => RefreshExplorerNameHint();
        storageBox.SelectionChanged += (_, _) => RefreshExplorerNameHint();
        RefreshExplorerNameHint();
        panel.Children.Add(explorerNameHint);
        panel.Children.Add(Row("Storage", storageBox));
        panel.Children.Add(localRow);
        panel.Children.Add(endpointRow);
        panel.Children.Add(regionRow);
        panel.Children.Add(bucketRow);
        panel.Children.Add(prefixRow);
        panel.Children.Add(accessKeyRow);
        panel.Children.Add(secretRow);
        panel.Children.Add(pathStyleRow);
        panel.Children.Add(FieldRow("Vault password", "The password that unlocks this Cryptomator vault. Not an S3 key.", passwordBox));
        panel.Children.Add(confirmRow);
        panel.Children.Add(warning);
        panel.Children.Add(savePasswordCheck);
        panel.Children.Add(autoReconnectCheck);
        panel.Children.Add(removeCheck);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Add Vault",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "Add Vault",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        AddVaultDraft Snapshot() => new()
        {
            CreateNew = createRadio.IsChecked == true,
            Name = nameBox.Text ?? "",
            StorageMode = storageBox.SelectedIndex == 1 ? "local" : "s3",
            LocalVaultPath = localPathBox.Text ?? "",
            Endpoint = endpointBox.Text ?? "",
            Region = regionBox.Text ?? "",
            Bucket = bucketBox.Text ?? "",
            Prefix = prefixBox.Text ?? "",
            AccessKey = accessKeyBox.Text ?? "",
            PathStyle = pathStyleCheck.IsChecked == true,
            AutoReconnect = autoReconnectCheck.IsChecked == true,
            RemoveFromPcWhenLocked = removeCheck.IsChecked == true,
        };

        void ApplyMode()
        {
            var create = createRadio.IsChecked == true;
            var local = storageBox.SelectedIndex == 1;
            localRow.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            foreach (var r in new UIElement[] { endpointRow, regionRow, bucketRow, accessKeyRow, secretRow, pathStyleRow })
                r.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
            // Local vaults still use a prefix (subfolder); only the access key ID box is S3-only.
            accessKeyRow.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
            confirmRow.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
            warning.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
            dialog.PrimaryButtonText = create ? "Create Vault" : "Add Vault";
        }

        void SaveDraft() => Snapshot().Save(AppPaths.AddVaultDraftPath);

        openRadio.Click += (_, _) => { ApplyMode(); SaveDraft(); };
        createRadio.Click += (_, _) => { ApplyMode(); SaveDraft(); };
        storageBox.SelectionChanged += (_, _) => { ApplyMode(); SaveDraft(); };
        foreach (var box in new[] { nameBox, localPathBox, endpointBox, regionBox, bucketBox, prefixBox, accessKeyBox })
            box.TextChanged += (_, _) => SaveDraft();
        foreach (var check in new[] { pathStyleCheck, autoReconnectCheck, removeCheck })
            check.Click += (_, _) => SaveDraft();
        browseButton.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) localPathBox.Text = folder.Path;
            }
            catch (Exception ex) { errorText.Text = ex.Message; }
        };
        ApplyMode();

        dialog.PrimaryButtonClick += async (d, args) =>
        {
            var deferral = args.GetDeferral();
            d.IsPrimaryButtonEnabled = false;
            errorText.Text = createRadio.IsChecked == true ? "Creating vault…" : "Checking vault…";
            try
            {
                var snap = Snapshot();
                var request = new AddVaultRequest(
                    snap.CreateNew ? AddVaultMode.CreateNew : AddVaultMode.OpenExisting,
                    string.IsNullOrWhiteSpace(snap.Name) ? null : snap.Name,
                    snap.ToSettings(),
                    passwordBox.Password ?? "",
                    confirmBox.Password ?? "",
                    string.IsNullOrEmpty(secretKeyBox.Password) ? null : secretKeyBox.Password,
                    savePasswordCheck.IsChecked == true,
                    snap.RemoveFromPcWhenLocked);
                if (request.Mode == AddVaultMode.OpenExisting && string.IsNullOrEmpty(request.Password) && request.SavePassword)
                    throw new InvalidOperationException("Enter the vault password (or clear \"Save password\" to type it at each unlock).");
                var p = await _vm.AddVaultFromWindowAsync(request);
                passwordBox.Password = "";
                confirmBox.Password = "";
                secretKeyBox.Password = "";
                UiNote(request.Mode == AddVaultMode.CreateNew ? $"Created vault \"{p.Name}\"." : $"Added vault \"{p.Name}\".");
            }
            catch (Exception ex)
            {
                errorText.Text = ex.Message;
                args.Cancel = true;
            }
            finally
            {
                d.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        LoadFromVm();
    }

    // ---- per-vault actions ------------------------------------------------------------------

    private async void OnBackUpVaultKey(object sender, RoutedEventArgs e)
    {
        if (_vm.ActiveVault is null) { UiNote("No vault yet."); return; }
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            var dir = await _vm.BackUpVaultKeyAsync(_vm.ActiveVault.Id, folder.Path);
            UiNote($"Vault key saved to {dir}. It is still protected by the vault password; keep it somewhere safe.");
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private async void OnLockAll(object sender, RoutedEventArgs e)
    {
        try { await _vm.LockAllAsync(); }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnRemoveWhenLockedClick(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _vm.ActiveVault is not { } active) return;
        try
        {
            var on = RemoveWhenLockedCheck.IsChecked == true;
            _vm.SetRemoveWhenLocked(active.Id, on);
            UiNote(on
                ? $"\"{active.Name}\" will be removed from this PC when locked (after its uploads finish)."
                : $"\"{active.Name}\" stays on this PC when locked.");
        }
        catch (Exception ex) { VmLog(ex); }
    }

    private void OnSaveSecretKey(object sender, RoutedEventArgs e)
    {
        try
        {
            _vm.SaveSecretKeyToStore(SecretKeyBox.Password ?? "");
            SecretKeyBox.Password = "";
        }
        catch (Exception ex) { VmLog(ex); }
    }

    // ---- Remove from this PC when locked: prompts ------------------------------------------

    /// <summary>Keep Waiting / Lock Without Removing / Cancel Lock (Quit wording at quit). Safe default: keep files.</summary>
    internal Task<LockRemovalChoice> AskLockRemovalPendingAsync(string vaultName, int pending, LockRemovalPurpose purpose)
    {
        var tcs = new TaskCompletionSource<LockRemovalChoice>();
        var quit = purpose == LockRemovalPurpose.Quit;
        var queued = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                RestoreFromTray();
                var files = pending == 1 ? "1 change" : $"{pending} changes";
                var dialog = new ContentDialog
                {
                    Title = $"\"{vaultName}\" hasn't finished uploading",
                    Content = new TextBlock
                    {
                        Text = $"{files} in \"{vaultName}\" haven't reached the vault yet, so CryptoMako can't remove it from this PC without losing them. "
                               + (quit
                                   ? "Keep waiting, quit and keep this vault's files on this PC, or cancel quitting."
                                   : "Keep waiting, lock it and keep its files on this PC, or cancel locking."),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    PrimaryButtonText = "Keep Waiting",
                    SecondaryButtonText = quit ? "Quit Without Removing" : "Lock Without Removing",
                    CloseButtonText = quit ? "Cancel Quit" : "Cancel Lock",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Content.XamlRoot,
                };
                var result = await dialog.ShowAsync();
                tcs.TrySetResult(result switch
                {
                    ContentDialogResult.Primary => LockRemovalChoice.Wait,
                    ContentDialogResult.Secondary => LockRemovalChoice.LockKeepingOnPc,
                    _ => LockRemovalChoice.CancelLock,
                });
            }
            catch
            {
                tcs.TrySetResult(LockRemovalChoice.LockKeepingOnPc);
            }
        });
        if (!queued) tcs.TrySetResult(LockRemovalChoice.LockKeepingOnPc);
        return tcs.Task;
    }

    /// <summary>After removal, files whose upload failed were copied out first: say where.</summary>
    internal async void ShowPreservedNotice(string vaultName, string folder)
    {
        try
        {
            UiNote($"\"{vaultName}\" was removed from this PC. Files that never reached the vault were kept in {folder}.");
            var dialog = new ContentDialog
            {
                Title = "Unsynced files kept",
                Content = new TextBlock
                {
                    Text = $"Some files in \"{vaultName}\" never reached the vault. Copies were kept in:\n{folder}",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Show in Explorer",
                CloseButtonText = "OK",
                XamlRoot = Content.XamlRoot,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
        }
        catch { /* notice only */ }
    }

    // ---- backup destinations -------------------------------------------------------------

    private bool IsDestinationUnlocked(BackupSource s)
    {
        var p = s.ResolveDestination(_vm.VaultProfiles);
        if (p is null) return _vm.VaultProfiles.Count == 0 && _vm.IsUnlocked;
        return _vm.ControllerFor(p.Id)?.IsUnlocked == true;
    }

    private void RefreshBackupDestinationPicker()
    {
        var wasSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            BackupDestinationPicker.Items.Clear();
            foreach (var p in _vm.VaultProfiles)
                BackupDestinationPicker.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
            var id = SelectedBackupSourceId();
            var source = id is null ? null : _vm.BackupSources.Sources.FirstOrDefault(s => s.Id == id);
            BackupDestinationPicker.IsEnabled = source is not null && _vm.VaultProfiles.Count > 1 && !_vm.IsBackupSyncRunning;
            var dest = source?.ResolveDestination(_vm.VaultProfiles);
            BackupDestinationPicker.SelectedIndex = dest is null ? -1 : _vm.VaultProfiles.ToList().FindIndex(p => p.Id == dest.Id);
            BackupDestinationPicker.PlaceholderText = source is null ? "select a source" : "pick a vault";
        }
        finally
        {
            _syncingUi = wasSyncing;
        }
    }

    private void OnBackupDestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || BackupDestinationPicker.SelectedItem is not ComboBoxItem { Tag: string vaultId }) return;
        var sourceId = SelectedBackupSourceId();
        if (sourceId is null) return;
        try
        {
            _vm.SetBackupDestination(sourceId, vaultId);
            RefreshBackupSourcesListUi();
        }
        catch (Exception ex) { VmLog(ex, backupHint: true); }
    }
}
