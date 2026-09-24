from pathlib import Path
import re

# ---- MainWindow.xaml Backup tab ----
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml")
t = p.read_text(encoding="utf-8")
old = '''          <TextBlock x:Name="BackupRemoteHintText" Foreground="OrangeRed" FontWeight="SemiBold" />
          <TextBlock Text="Sources" FontWeight="SemiBold" />
          <TextBox x:Name="BackupSourcesBox" AcceptsReturn="True" Height="80" IsReadOnly="True"
                   TextWrapping="Wrap" FontFamily="Consolas" />
          <StackPanel Orientation="Horizontal" Spacing="8">
            <TextBlock Text="Add path" Width="100" VerticalAlignment="Center" />
            <TextBox x:Name="BackupSourceBox" Width="420" PlaceholderText="path to cleartext folder" />
            <Button Content="Browse..." Click="OnBrowseBackupSource" />
          </StackPanel>
          <StackPanel Orientation="Horizontal" Spacing="8">
            <TextBlock Text="Vault folder" Width="100" VerticalAlignment="Center" />
            <TextBox x:Name="VaultFolderBox" Width="240" />
            <Button Content="Add source" Click="OnAddBackupSource" />
            <Button Content="Clear sources" Click="OnClearBackupSources" />
          </StackPanel>'''
new = '''          <TextBlock x:Name="BackupRemoteHintText" Foreground="OrangeRed" FontWeight="SemiBold" TextWrapping="Wrap" />
          <TextBlock x:Name="BackupOverlapBannerText" Foreground="DarkOrange" FontWeight="SemiBold"
                     TextWrapping="Wrap" Visibility="Collapsed" />
          <TextBlock Text="Sources" FontWeight="SemiBold" />
          <ListBox x:Name="BackupSourcesList" Height="110" FontFamily="Consolas"
                   SelectionMode="Single" />
          <StackPanel Orientation="Horizontal" Spacing="8">
            <Button Content="Remove selected" Click="OnRemoveBackupSource" />
            <Button Content="Clear sources" Click="OnClearBackupSources" />
          </StackPanel>
          <StackPanel Orientation="Horizontal" Spacing="8">
            <TextBlock Text="Add path" Width="100" VerticalAlignment="Center" />
            <TextBox x:Name="BackupSourceBox" Width="420" PlaceholderText="path to cleartext folder" />
            <Button Content="Browse..." Click="OnBrowseBackupSource" />
          </StackPanel>
          <StackPanel Orientation="Horizontal" Spacing="8">
            <TextBlock Text="Vault folder" Width="100" VerticalAlignment="Center" />
            <TextBox x:Name="VaultFolderBox" Width="240" />
            <Button Content="Add source" Click="OnAddBackupSource" />
          </StackPanel>'''
if old not in t:
    raise SystemExit("xaml backup block not found")
t = t.replace(old, new, 1)
p.write_text(t, encoding="utf-8")
print("MainWindow.xaml OK")

# ---- MainWindow.xaml.cs ----
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml.cs")
t = p.read_text(encoding="utf-8")

# RefreshStatusStrip: replace BackupSourcesBox + add overlap + list rebuild
old = '''        BackupRemoteHintText.Text = _vm.RemoteChangeHint;
        LogBox.Text = _vm.Log;
        BackupSourcesBox.Text = _vm.BackupSourcesSummary;'''
new = '''        // Prefer Sync/remote error text; overlap banner is separate (always visible when set).
        if (!string.IsNullOrEmpty(_vm.RemoteChangeHint))
            BackupRemoteHintText.Text = _vm.RemoteChangeHint;
        LogBox.Text = _vm.Log;
        RefreshBackupSourcesListUi();
        RefreshBackupOverlapBanner();'''
if old not in t:
    raise SystemExit("RefreshStatusStrip sources bit missing")
t = t.replace(old, new, 1)

# OnAddBackupSource: keep warn visible
old = '''            _vm.AddBackupSource(_vm.BackupSource, string.IsNullOrWhiteSpace(_vm.VaultFolder) ? null : _vm.VaultFolder);
            RefreshStatusStrip();'''
new = '''            var warn = _vm.AddBackupSource(_vm.BackupSource, string.IsNullOrWhiteSpace(_vm.VaultFolder) ? null : _vm.VaultFolder);
            RefreshStatusStrip();
            if (!string.IsNullOrEmpty(warn))
                UiNote(warn);'''
if old not in t:
    raise SystemExit("OnAddBackupSource missing")
t = t.replace(old, new, 1)

# Insert Remove handler + helpers before OnClearBackupSources
old = '''    private void OnClearBackupSources(object sender, RoutedEventArgs e)
    {
        try
        {
            foreach (var id in _vm.BackupSources.Sources.Select(s => s.Id).ToList())
                _vm.RemoveBackupSource(id);
            RefreshStatusStrip();
        }
        catch (Exception ex) { VmLog(ex); }
    }'''
new = '''    private void OnRemoveBackupSource(object sender, RoutedEventArgs e)
    {
        try
        {
            if (BackupSourcesList.SelectedItem is not BackupSourceListItem item)
            {
                UiNote("Select a backup source to remove.");
                return;
            }
            _vm.RemoveBackupSource(item.Id);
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
        var selectedId = (BackupSourcesList.SelectedItem as BackupSourceListItem)?.Id;
        BackupSourcesList.Items.Clear();
        foreach (var s in _vm.BackupSources.Sources)
        {
            var item = new BackupSourceListItem(s.Id, $"{s.VaultFolderName} ← {s.Path}");
            BackupSourcesList.Items.Add(item);
            if (selectedId is not null && selectedId == s.Id)
                BackupSourcesList.SelectedItem = item;
        }
    }

    private sealed class BackupSourceListItem
    {
        public BackupSourceListItem(string id, string label)
        {
            Id = id;
            Label = label;
        }
        public string Id { get; }
        public string Label { get; }
        public override string ToString() => Label;
    }'''
if old not in t:
    raise SystemExit("OnClearBackupSources missing")
t = t.replace(old, new, 1)

# VmLog already sets BackupRemoteHintText on backupHint — also refresh overlap after errors
# Ensure using Visibility is available (WinUI) — already used elsewhere

p.write_text(t, encoding="utf-8")
print("MainWindow.xaml.cs OK")
