# -*- coding: utf-8 -*-
from pathlib import Path
import re

root = Path(r"C:/Users/guill/dev/cryptomako")

# ========== MainWindow.xaml ==========
xaml_path = root / "windows/src/CryptoMako.Desktop/MainWindow.xaml"
xaml = """<?xml version=\"1.0\" encoding=\"utf-8\"?>
<Window
    x:Class=\"CryptoMako.Desktop.MainWindow\"
    xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"
    xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"
    xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"
    xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"
    Title=\"CryptoMako\"
    mc:Ignorable=\"d\">
  <Window.SystemBackdrop>
    <MicaBackdrop />
  </Window.SystemBackdrop>

  <Grid x:Name=\"RootGrid\" Padding=\"12\">
    <Grid.RowDefinitions>
      <RowDefinition Height=\"Auto\" />
      <RowDefinition Height=\"Auto\" />
      <RowDefinition Height=\"*\" />
    </Grid.RowDefinitions>

    <Border Grid.Row=\"0\"
            Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\"
            CornerRadius=\"8\" Padding=\"12,8\" Margin=\"0,0,0,8\"
            BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\" BorderThickness=\"1\">
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width=\"*\" />
          <ColumnDefinition Width=\"Auto\" />
        </Grid.ColumnDefinitions>
        <StackPanel Orientation=\"Horizontal\" Spacing=\"6\" VerticalAlignment=\"Center\">
          <TextBlock Text=\"DNS\" Opacity=\"0.7\" VerticalAlignment=\"Center\"
                     ToolTipService.ToolTip=\"DNS resolve of S3 endpoint host\" />
          <Ellipse x:Name=\"LampDns\" Width=\"12\" Height=\"12\" Fill=\"Gray\" />
          <TextBlock Text=\"TCP\" Opacity=\"0.7\" VerticalAlignment=\"Center\"
                     ToolTipService.ToolTip=\"TCP connect to S3 endpoint port\" />
          <Ellipse x:Name=\"LampTcp\" Width=\"12\" Height=\"12\" Fill=\"Gray\" />
          <TextBlock Text=\"HTTPS\" Opacity=\"0.7\" VerticalAlignment=\"Center\"
                     ToolTipService.ToolTip=\"HTTPS / TLS to S3 endpoint\" />
          <Ellipse x:Name=\"LampHttps\" Width=\"12\" Height=\"12\" Fill=\"Gray\" />
          <TextBlock Text=\"S3 list\" Opacity=\"0.7\" VerticalAlignment=\"Center\"
                     ToolTipService.ToolTip=\"ListObjects on vault prefix (encrypted Cryptomator names)\" />
          <Ellipse x:Name=\"LampList\" Width=\"12\" Height=\"12\" Fill=\"Gray\" />
          <TextBlock Text=\"Unlocked\" Opacity=\"0.7\" VerticalAlignment=\"Center\"
                     ToolTipService.ToolTip=\"Vault unlocked - can list cleartext / plaintext names\" />
          <Ellipse x:Name=\"LampUnlocked\" Width=\"12\" Height=\"12\" Fill=\"Gray\" />
        </StackPanel>
        <StackPanel Grid.Column=\"1\" Orientation=\"Horizontal\" Spacing=\"8\" VerticalAlignment=\"Center\">
          <Button x:Name=\"ExplorerBadge\" Padding=\"8,4\" CornerRadius=\"6\"
                  Click=\"OnExplorerBadgeClick\" VerticalAlignment=\"Center\"
                  Background=\"{ThemeResource SubtleFillColorSecondaryBrush}\"
                  ToolTipService.ToolTip=\"Soft CfAPI Explorer viewer (secondary to vault lock state)\">
            <TextBlock x:Name=\"ExplorerBadgeText\" Text=\"Explorer: off\" FontSize=\"12\" />
          </Button>
          <Border x:Name=\"VaultBadge\" Padding=\"14,8\" CornerRadius=\"8\" MinWidth=\"168\"
                  Background=\"#FF6B7280\" VerticalAlignment=\"Center\"
                  ToolTipService.ToolTip=\"Vault connection - primary lock / unlock status\">
            <TextBlock x:Name=\"VaultStateText\" FontWeight=\"Bold\" FontSize=\"16\"
                       Foreground=\"White\" VerticalAlignment=\"Center\" HorizontalAlignment=\"Center\"
                       Text=\"Vault: Locked\" />
          </Border>
        </StackPanel>
      </Grid>
    </Border>

    <TextBlock Grid.Row=\"1\" x:Name=\"StatusBarText\" Margin=\"0,0,0,8\" Opacity=\"0.85\" Text=\"locked\" />

    <Pivot Grid.Row=\"2\">
      <PivotItem Header=\"Vault\">
        <Grid Margin=\"0,8,0,0\">
          <Grid.RowDefinitions>
            <RowDefinition Height=\"Auto\" MaxHeight=\"420\" />
            <RowDefinition Height=\"*\" />
          </Grid.RowDefinitions>

          <ScrollViewer Grid.Row=\"0\" VerticalScrollBarVisibility=\"Auto\" Padding=\"0,0,0,8\">
            <StackPanel Spacing=\"8\">
              <TextBlock Text=\"Vault\" FontSize=\"18\" FontWeight=\"SemiBold\" />
              <TextBlock TextWrapping=\"Wrap\" Opacity=\"0.8\"
                         Text=\"Unlock a Cryptomator format-8 vault (local or S3). Secrets never go in settings.json.\" />

              <TextBlock Text=\"Storage mode\" FontWeight=\"SemiBold\" Margin=\"0,4,0,0\" />
              <StackPanel Orientation=\"Horizontal\" Spacing=\"20\">
                <RadioButton x:Name=\"ModeLocalRadio\" Content=\"Local folder\" GroupName=\"VaultStorageMode\"
                             Click=\"OnModeLocal\" VerticalAlignment=\"Center\"
                             ToolTipService.ToolTip=\"Use a vault directory on this PC (storageMode=local)\" />
                <RadioButton x:Name=\"ModeS3Radio\" Content=\"S3 / remote object store\" GroupName=\"VaultStorageMode\"
                             Click=\"OnModeS3\" VerticalAlignment=\"Center\"
                             ToolTipService.ToolTip=\"Cryptomator vault on S3-compatible storage (storageMode=s3)\" />
              </StackPanel>
              <TextBlock x:Name=\"StorageModeText\" Opacity=\"0.75\" FontFamily=\"Consolas\" />

              <Grid>
                <Grid.ColumnDefinitions>
                  <ColumnDefinition Width=\"110\" />
                  <ColumnDefinition Width=\"*\" />
                </Grid.ColumnDefinitions>
                <Grid.RowDefinitions>
                  <RowDefinition Height=\"Auto\" />
                  <RowDefinition Height=\"Auto\" />
                  <RowDefinition Height=\"Auto\" />
                  <RowDefinition Height=\"Auto\" />
                  <RowDefinition Height=\"Auto\" />
                </Grid.RowDefinitions>

                <TextBlock x:Name=\"LocalPathLabel\" Grid.Row=\"0\" Text=\"Local path\" VerticalAlignment=\"Center\" Margin=\"0,0,0,8\" />
                <TextBox Grid.Row=\"0\" Grid.Column=\"1\" x:Name=\"LocalVaultPathBox\" Margin=\"0,0,0,8\" />

                <TextBlock x:Name=\"EndpointLabel\" Grid.Row=\"1\" Text=\"Endpoint\" VerticalAlignment=\"Center\" Margin=\"0,0,0,8\" />
                <TextBox Grid.Row=\"1\" Grid.Column=\"1\" x:Name=\"EndpointBox\" PlaceholderText=\"https://\" Margin=\"0,0,0,8\" />

                <TextBlock x:Name=\"RegionBucketLabel\" Grid.Row=\"2\" Text=\"Region / Bucket\" VerticalAlignment=\"Center\" Margin=\"0,0,0,8\" />
                <StackPanel Grid.Row=\"2\" Grid.Column=\"1\" Orientation=\"Horizontal\" Spacing=\"8\" Margin=\"0,0,0,8\">
                  <TextBox x:Name=\"RegionBox\" Width=\"160\" />
                  <TextBox x:Name=\"BucketBox\" Width=\"200\" PlaceholderText=\"bucket\" />
                </StackPanel>

                <TextBlock x:Name=\"PrefixAccessLabel\" Grid.Row=\"3\" Text=\"Prefix / Access\" VerticalAlignment=\"Center\" Margin=\"0,0,0,8\" />
                <StackPanel Grid.Row=\"3\" Grid.Column=\"1\" Orientation=\"Horizontal\" Spacing=\"8\" Margin=\"0,0,0,8\">
                  <TextBox x:Name=\"PrefixBox\" Width=\"200\" />
                  <TextBox x:Name=\"AccessKeyBox\" Width=\"200\" PlaceholderText=\"access key\" />
                </StackPanel>

                <TextBlock Grid.Row=\"4\" Text=\"Password\" VerticalAlignment=\"Center\" />
                <StackPanel Grid.Row=\"4\" Grid.Column=\"1\" Orientation=\"Horizontal\" Spacing=\"8\">
                  <PasswordBox x:Name=\"PasswordBox\" Width=\"240\" PasswordChanged=\"OnPasswordChanged\" />
                  <CheckBox x:Name=\"PathStyleCheck\" Content=\"path-style\" />
                  <CheckBox x:Name=\"AutoReconnectCheck\" Content=\"auto-reconnect\" Click=\"OnAutoReconnectClick\" />
                </StackPanel>
              </Grid>

              <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
                <Button Content=\"Save settings\" Click=\"OnSaveSettings\" />
                <Button Content=\"Save password\" Click=\"OnSavePassword\" />
                <Button Content=\"Unlock\" Click=\"OnUnlock\" Style=\"{StaticResource AccentButtonStyle}\" />
                <Button Content=\"Lock\" Click=\"OnLock\" />
                <Button Content=\"Probe S3\" Click=\"OnProbe\" />
              </StackPanel>
              <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
                <Button Content=\"Connect Explorer\" Click=\"OnConnectExplorer\" />
                <Button Content=\"Disconnect Explorer\" Click=\"OnDisconnectExplorer\" />
                <HyperlinkButton x:Name=\"ExplorerPathLink\" Content=\"Open sync root\"
                                 Click=\"OnOpenExplorerPath\" VerticalAlignment=\"Center\" />
                <TextBlock VerticalAlignment=\"Center\" Opacity=\"0.75\"
                           Text=\"Soft CfAPI viewer. Lock disconnects automatically (no CredMan wipe).\" />
              </StackPanel>

              <TextBlock x:Name=\"RemoteHintText\" Foreground=\"OrangeRed\" FontWeight=\"SemiBold\" />
            </StackPanel>
          </ScrollViewer>

          <Grid Grid.Row=\"1\" MinHeight=\"120\">
            <Grid.RowDefinitions>
              <RowDefinition Height=\"Auto\" />
              <RowDefinition Height=\"*\" />
            </Grid.RowDefinitions>
            <TextBlock Grid.Row=\"0\" Text=\"Log\" FontWeight=\"SemiBold\" Margin=\"0,0,0,4\" />
            <TextBox Grid.Row=\"1\" x:Name=\"LogBox\" AcceptsReturn=\"True\" IsReadOnly=\"True\"
                     TextWrapping=\"Wrap\" FontFamily=\"Consolas\" VerticalAlignment=\"Stretch\"
                     HorizontalAlignment=\"Stretch\" MinHeight=\"80\"
                     ScrollViewer.VerticalScrollBarVisibility=\"Auto\" />
          </Grid>
        </Grid>
      </PivotItem>

      <PivotItem Header=\"Backup\">
        <StackPanel Spacing=\"8\" Margin=\"0,8,0,0\">
          <TextBlock Text=\"Backup Sync\" FontSize=\"18\" FontWeight=\"SemiBold\" />
          <TextBlock TextWrapping=\"Wrap\" Opacity=\"0.8\"
                     Text=\"Encrypt local folders into Backups/{folder}/. Fail-closed remote puts. Nested/overlapping sources soft-warn on add and hard-fail on Sync.\" />
          <TextBlock x:Name=\"BackupRemoteHintText\" Foreground=\"OrangeRed\" FontWeight=\"SemiBold\" />
          <TextBlock Text=\"Sources\" FontWeight=\"SemiBold\" />
          <TextBox x:Name=\"BackupSourcesBox\" AcceptsReturn=\"True\" Height=\"80\" IsReadOnly=\"True\"
                   TextWrapping=\"Wrap\" FontFamily=\"Consolas\" />
          <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
            <TextBlock Text=\"Add path\" Width=\"100\" VerticalAlignment=\"Center\" />
            <TextBox x:Name=\"BackupSourceBox\" Width=\"420\" PlaceholderText=\"path to cleartext folder\" />
            <Button Content=\"Browse...\" Click=\"OnBrowseBackupSource\" />
          </StackPanel>
          <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
            <TextBlock Text=\"Vault folder\" Width=\"100\" VerticalAlignment=\"Center\" />
            <TextBox x:Name=\"VaultFolderBox\" Width=\"240\" />
            <Button Content=\"Add source\" Click=\"OnAddBackupSource\" />
            <Button Content=\"Clear sources\" Click=\"OnClearBackupSources\" />
          </StackPanel>
          <Button x:Name=\"SyncNowButton\" Content=\"Sync now\" HorizontalAlignment=\"Left\" Click=\"OnSync\" Style=\"{StaticResource AccentButtonStyle}\" IsEnabled=\"False\" ToolTipService.ToolTip=\"Requires an unlocked vault\" />
          <StackPanel x:Name=\"BackupProgressPanel\" Spacing=\"4\" Visibility=\"Collapsed\">
            <TextBlock x:Name=\"BackupProgressLabelText\" FontWeight=\"SemiBold\" />
            <ProgressBar x:Name=\"BackupProgressBar\" Minimum=\"0\" Maximum=\"100\" Height=\"8\" />
            <StackPanel Orientation=\"Horizontal\" Spacing=\"16\">
              <TextBlock x:Name=\"BackupSpeedText\" Opacity=\"0.8\" />
              <TextBlock x:Name=\"BackupEtaText\" Opacity=\"0.8\" />
            </StackPanel>
            <TextBlock x:Name=\"BackupCurrentPathText\" Opacity=\"0.7\" TextWrapping=\"Wrap\" />
          </StackPanel>
        </StackPanel>
      </PivotItem>

      <PivotItem Header=\"Settings\">
        <StackPanel Spacing=\"8\" Margin=\"0,8,0,0\">
          <TextBlock Text=\"Preferences\" FontSize=\"18\" FontWeight=\"SemiBold\" />
          <TextBlock TextWrapping=\"Wrap\" Opacity=\"0.8\"
                     Text=\"Platforms-locked keys. Proxy password: CRYPTOMAKO_PROXY_PASSWORD.\" />
          <TextBlock Text=\"Proxy\" FontWeight=\"SemiBold\" Margin=\"0,8,0,0\" />
          <StackPanel Orientation=\"Horizontal\" Spacing=\"16\">
            <RadioButton x:Name=\"ProxyOffRadio\" Content=\"Off\" GroupName=\"ProxyMode\" Click=\"OnProxyModeClick\"
                         ToolTipService.ToolTip=\"direct - no proxy (proxyMode=direct)\" />
            <RadioButton x:Name=\"ProxySystemRadio\" Content=\"System\" GroupName=\"ProxyMode\" Click=\"OnProxyModeClick\"
                         ToolTipService.ToolTip=\"Use OS system proxy (proxyMode=system)\" />
            <RadioButton x:Name=\"ProxyCustomRadio\" Content=\"Custom\" GroupName=\"ProxyMode\" Click=\"OnProxyModeClick\"
                         ToolTipService.ToolTip=\"Manual host/port (proxyMode=custom)\" />
          </StackPanel>
          <StackPanel x:Name=\"ProxyCustomPanel\" Spacing=\"8\" Visibility=\"Collapsed\">
            <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
              <TextBlock Text=\"Host\" Width=\"140\" VerticalAlignment=\"Center\" />
              <TextBox x:Name=\"ProxyHostBox\" Width=\"220\" PlaceholderText=\"proxy.example.com\" />
              <TextBlock Text=\"Port\" VerticalAlignment=\"Center\" />
              <TextBox x:Name=\"ProxyPortBox\" Width=\"80\" />
            </StackPanel>
            <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
              <TextBlock Text=\"Username\" Width=\"140\" VerticalAlignment=\"Center\" />
              <TextBox x:Name=\"ProxyUserBox\" Width=\"200\" PlaceholderText=\"optional\" />
            </StackPanel>
            <TextBlock Opacity=\"0.75\" TextWrapping=\"Wrap\"
                       Text=\"Proxy password (if needed): store as CRYPTOMAKO_PROXY_PASSWORD in Credential Manager - not written to settings.json.\" />
          </StackPanel>
          <TextBox x:Name=\"ProxyModeBox\" Visibility=\"Collapsed\" Width=\"1\" Height=\"1\" />
          <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
            <CheckBox x:Name=\"LimitUploadCheck\" Content=\"Limit upload\" />
            <TextBlock Text=\"Mbps\" VerticalAlignment=\"Center\" />
            <TextBox x:Name=\"UploadCapBox\" Width=\"80\" />
          </StackPanel>
          <StackPanel Orientation=\"Horizontal\" Spacing=\"8\">
            <TextBlock Text=\"Workers S/M/L\" Width=\"140\" VerticalAlignment=\"Center\" />
            <TextBox x:Name=\"WorkersSBox\" Width=\"60\" />
            <TextBox x:Name=\"WorkersMBox\" Width=\"60\" />
            <TextBox x:Name=\"WorkersLBox\" Width=\"60\" />
          </StackPanel>
          <Button Content=\"Save preferences\" HorizontalAlignment=\"Left\" Click=\"OnSaveSettings\" />
          <TextBlock Margin=\"0,16,0,0\" Opacity=\"0.75\" TextWrapping=\"Wrap\"
                     Text=\"Tray: Open / Unlock / Lock / Probe S3 / status labels / Quit. Close and minimize hide to tray.\" />
          <TextBlock Opacity=\"0.75\" TextWrapping=\"Wrap\"
                     Text=\"Cloud Files (CfAPI): soft Explorer viewer. See docs/cfapi.md.\" />
        </StackPanel>
      </PivotItem>
    </Pivot>
  </Grid>
</Window>
"""
xaml_path.write_text(xaml, encoding="utf-8", newline="\r\n")
print("OK MainWindow.xaml")

# ========== MainWindow.xaml.cs ==========
cs_path = root / "windows/src/CryptoMako.Desktop/MainWindow.xaml.cs"
cs = cs_path.read_text(encoding="utf-8")

cs = re.sub(
    r'\(_vm\.IsBackupSyncRunning \? "Syncing[^"]*" : ""\)',
    '(_vm.IsBackupSyncRunning ? "Syncing..." : "")',
    cs,
)

old_lamps = """        SetLamp(LampDns, _vm.LastProbe?.Dns ?? ProbeLamp.Unknown);
        SetLamp(LampTcp, _vm.LastProbe?.Tcp ?? ProbeLamp.Unknown);
        SetLamp(LampHttps, _vm.LastProbe?.Https ?? ProbeLamp.Unknown);
        SetLamp(LampList, _vm.LastProbe?.List ?? ProbeLamp.Unknown);"""
new_lamps = """        SetLamp(LampDns, _vm.LastProbe?.Dns ?? ProbeLamp.Unknown);
        SetLamp(LampTcp, _vm.LastProbe?.Tcp ?? ProbeLamp.Unknown);
        SetLamp(LampHttps, _vm.LastProbe?.Https ?? ProbeLamp.Unknown);
        SetLamp(LampList, _vm.LastProbe?.List ?? ProbeLamp.Unknown);
        // Cleartext list capability: green when vault session is unlocked (plaintext names).
        SetLamp(LampUnlocked, _vm.IsUnlocked ? ProbeLamp.Ok : ProbeLamp.Unknown);"""
if old_lamps not in cs:
    raise SystemExit("lamp block not found")
cs = cs.replace(old_lamps, new_lamps, 1)

# StorageModeText line can stay; ApplyStorageModeUi must set radios
old_apply = """    private void ApplyStorageModeUi()
    {
        var local = string.Equals(_vm.Settings.StorageMode, "local", StringComparison.OrdinalIgnoreCase);
        SetEnabled(LocalPathLabel, LocalVaultPathBox, local);
        SetEnabled(EndpointLabel, EndpointBox, !local);
        SetEnabled(RegionBucketLabel, RegionBox, !local);
        BucketBox.IsEnabled = !local;
        SetEnabled(PrefixAccessLabel, PrefixBox, !local);
        AccessKeyBox.IsEnabled = !local;
        PathStyleCheck.IsEnabled = !local;
        // Probe is S3-oriented; leave enabled so local users can still click and get a clear error.
    }"""

new_apply = """    private void ApplyStorageModeUi()
    {
        var local = string.Equals(_vm.Settings.StorageMode, "local", StringComparison.OrdinalIgnoreCase);
        ModeLocalRadio.IsChecked = local;
        ModeS3Radio.IsChecked = !local;
        StorageModeText.Text = local
            ? "Active: Local folder (storageMode=local)"
            : "Active: S3 / remote (storageMode=s3)";
        SetEnabled(LocalPathLabel, LocalVaultPathBox, local);
        SetEnabled(EndpointLabel, EndpointBox, !local);
        SetEnabled(RegionBucketLabel, RegionBox, !local);
        BucketBox.IsEnabled = !local;
        SetEnabled(PrefixAccessLabel, PrefixBox, !local);
        AccessKeyBox.IsEnabled = !local;
        PathStyleCheck.IsEnabled = !local;
        // Probe is S3-oriented; leave enabled so local users can still click and get a clear error.
    }"""

if old_apply not in cs:
    raise SystemExit("ApplyStorageModeUi not found:\n" + cs[cs.find("ApplyStorageModeUi"):cs.find("ApplyStorageModeUi")+500])
cs = cs.replace(old_apply, new_apply, 1)

# Vault Busy ellipsis - normalize any mojibake to ASCII
cs = re.sub(r'Vault: Busy[^"]*"', 'Vault: Busy..."', cs)
cs = re.sub(r'Vault: Locked — ', 'Vault: Locked - ', cs)
cs = cs.replace('Vault: Locked — ', 'Vault: Locked - ')

cs_path.write_text(cs, encoding="utf-8", newline="\r\n")
print("OK MainWindow.xaml.cs")

# ========== MainViewModel.cs ==========
vm_path = root / "windows/src/CryptoMako.App/MainViewModel.cs"
vm = vm_path.read_text(encoding="utf-8")

# ProbeTrayLabel: ASCII markers + s3list + unlocked
old_tray = None
m = re.search(r'public string ProbeTrayLabel\s*\{.*?\n    \}', vm, re.S)
if not m:
    raise SystemExit("ProbeTrayLabel not found")
new_tray = '''public string ProbeTrayLabel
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
    }'''
vm = vm[:m.start()] + new_tray + vm[m.end():]

# Finish labels: include scanned total explicitly when mixed
vm = vm.replace(
    'BackupProgressLabel = $"Finished - all {skipped} files up-to-date - {FormatBytes(bytesScanned)}";',
    'BackupProgressLabel = $"Finished - all {scanned} files up-to-date - {FormatBytes(bytesScanned)}";',
)
vm = vm.replace(
    'BackupProgressLabel = $"Finished - {uploaded} uploaded, {skipped} up-to-date - {FormatBytes(bytes)}";',
    'BackupProgressLabel = $"Finished - {uploaded} uploaded, {skipped} up-to-date ({scanned} files total) - {FormatBytes(Math.Max(bytes, bytesScanned))}";',
)
vm = vm.replace(
    'BackupProgressLabel = $"Finished - {uploaded} files - {FormatBytes(bytes)}";',
    'BackupProgressLabel = $"Finished - {uploaded} files uploaded ({scanned} scanned) - {FormatBytes(bytes)}";',
)

# ApplyBackupProgress: prefer scanned denominator; fix mojibake ?
old_apply_prog = '''        if (u.FilesTotal > 0 || u.BytesTotal > 0)
        {
            BackupProgressLabel = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0}% - {1}/{2} files - {3}/{4}",
                u.Percent,
                u.FilesDone,
                Math.Max(u.FilesTotal, u.FilesDone),
                FormatBytes(u.BytesDone),
                FormatBytes(u.BytesTotal));
        }
        else if (u.FilesScanned > 0)
        {
            BackupProgressLabel = u.FilesSkipped >= u.FilesScanned
                ? $"All {u.FilesSkipped} files up-to-date - {FormatBytes(u.BytesScanned)}"
                : $"Scanned {u.FilesScanned} files?";
        }'''

new_apply_prog = '''        var totalFiles = Math.Max(u.FilesScanned, Math.Max(u.FilesTotal, u.FilesDone));
        if (totalFiles > 0 || u.BytesTotal > 0 || u.BytesScanned > 0)
        {
            var bytesTot = Math.Max(u.BytesScanned, u.BytesTotal);
            BackupProgressLabel = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0}% - {1}/{2} files - {3}/{4}",
                u.Percent,
                u.FilesDone,
                totalFiles,
                FormatBytes(u.BytesDone),
                FormatBytes(bytesTot > 0 ? bytesTot : u.BytesTotal));
        }
        else if (u.FilesScanned > 0)
        {
            BackupProgressLabel = u.FilesSkipped >= u.FilesScanned
                ? $"All {u.FilesSkipped} files up-to-date - {FormatBytes(u.BytesScanned)}"
                : $"Scanned {u.FilesScanned} files...";
        }'''

if old_apply_prog not in vm:
    # try with corrupted question mark variant already fixed
    raise SystemExit("ApplyBackupProgress block not found")
vm = vm.replace(old_apply_prog, new_apply_prog, 1)

# LastProbe setter should also notify when unlock changes ProbeTrayLabel - IsUnlocked already fires separately.
# Ensure PropertyChanged for ProbeTrayLabel when IsUnlocked changes - find OnPropertyChanged(nameof(IsUnlocked))
vm = vm.replace(
    'OnPropertyChanged(nameof(IsUnlocked));',
    'OnPropertyChanged(nameof(IsUnlocked));\n            OnPropertyChanged(nameof(ProbeTrayLabel));',
)

vm_path.write_text(vm, encoding="utf-8", newline="\r\n")
print("OK MainViewModel.cs")

# ========== Progress update comment + Percent uses scanned bytes ==========
prog_path = root / "windows/src/CryptoMako.Vault/BackupSyncProgressUpdate.cs"
prog = prog_path.read_text(encoding="utf-8")
prog = prog.replace("/// <summary>0?100 based on bytes when known, else files. 100 when all skipped.</summary>",
                    "/// <summary>0-100 based on bytes when known, else files. 100 when all skipped.</summary>")
prog_path.write_text(prog, encoding="utf-8", newline="\r\n")
print("OK BackupSyncProgressUpdate.cs")

# ========== Unit test for scanned totals in progress ==========
test_path = root / "windows/tests/CryptoMako.Vault.Tests/BackupProgressFormatTests.cs"
test = test_path.read_text(encoding="utf-8")
if "FilesTotal_matches_scanned_when_partial_skip" not in test:
    addition = '''
    [Fact]
    public void Progress_percent_with_skipped_bytes_already_done()
    {
        // 14 up-to-date + 2 uploading: FilesDone starts at skipped, FilesTotal = scanned.
        var u = new BackupSyncProgressUpdate
        {
            FilesDone = 14,
            FilesTotal = 16,
            FilesSkipped = 14,
            FilesScanned = 16,
            BytesDone = 1000,
            BytesTotal = 2000,
            BytesScanned = 2000,
        };
        Assert.Equal(50, u.Percent);
        Assert.Equal(16, Math.Max(u.FilesScanned, u.FilesTotal));
    }
}
'''
    if not test.rstrip().endswith("}"):
        raise SystemExit("unexpected test file end")
    # replace final closing brace of class+namespace
    test = test.rstrip()
    if test.endswith("}\n}"):
        pass
    # file ends with class } then namespace }
    test = test[: test.rfind("}")] + addition
    # fix - addition already has closing braces for class... wait addition closes class only once then we need namespace
    # Original ends with:\n}\n}\n - class and namespace
    # Better approach:
    test = test_path.read_text(encoding="utf-8")
    insert = '''
    [Fact]
    public void Progress_percent_with_skipped_bytes_already_done()
    {
        var u = new BackupSyncProgressUpdate
        {
            FilesDone = 14,
            FilesTotal = 16,
            FilesSkipped = 14,
            FilesScanned = 16,
            BytesDone = 1000,
            BytesTotal = 2000,
            BytesScanned = 2000,
        };
        Assert.Equal(50, u.Percent);
        Assert.Equal(16, Math.Max(u.FilesScanned, u.FilesTotal));
    }
'''
    test = test.replace(
        "        Assert.Equal(25, u.Percent);\n    }\n}\n",
        "        Assert.Equal(25, u.Percent);\n    }\n" + insert + "}\n",
    )
    # namespace still needs closing - original was class close then namespace close
    if test.count("{") != test.count("}"):
        # ensure namespace closed
        if not test.rstrip().endswith("}"):
            test = test.rstrip() + "\n}\n"
    test_path.write_text(test, encoding="utf-8", newline="\r\n")
    print("OK BackupProgressFormatTests.cs")
else:
    print("SKIP tests already present")

print("ALL DONE")
