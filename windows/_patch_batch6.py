from pathlib import Path
import re

p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml.cs")
t = p.read_text(encoding="utf-8")
nl = "\r\n" if "\r\n" in t else "\n"

# RefreshStatusStrip: replace explorer badge block with LampExplorer; drop RefreshVaultBadge call usage of badges
old = '''        // Vault badge is the primary connection signal (top-right, larger than Explorer).
        RefreshVaultBadge();

        if (_vm.IsExplorerViewerConnected)
        {
            ExplorerBadgeText.Text = "Explorer: connected";
            ExplorerBadge.Background = new SolidColorBrush(Color.FromArgb(255, 20, 140, 80));
            ExplorerPathLink.Content = "Open " + AppPaths.SyncRootPath;
        }
        else
        {
            ExplorerBadgeText.Text = "Explorer: off";
            ExplorerBadge.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
            ExplorerPathLink.Content = "Open sync root";
        }

        // Backup Sync requires an unlocked vault — greyed when locked/disconnected.
        SyncNowButton.IsEnabled = _vm.IsUnlocked;'''

new = '''        // Compact vault state lives in the top-bar StatusBarText (no large badges).
        RefreshVaultStatusText();

        SetLamp(LampExplorer, _vm.IsExplorerViewerConnected ? ProbeLamp.Ok : ProbeLamp.Unknown);
        ExplorerPathLink.Content = _vm.IsExplorerViewerConnected
            ? ("Open " + AppPaths.SyncRootPath)
            : "Open sync root";

        // Backup Sync requires an unlocked vault — greyed when locked/disconnected.
        SyncNowButton.IsEnabled = _vm.IsUnlocked;'''

if old not in t:
    raise SystemExit("RefreshStatusStrip explorer/vault block missing")
t = t.replace(old, new, 1)

# Replace RefreshVaultBadge method with RefreshVaultStatusText
old = '''    private void RefreshVaultBadge()
    {
        if (_vm.Busy)
        {
            VaultStateText.Text = "Vault: Busy...";
            VaultBadge.Background = new SolidColorBrush(Color.FromArgb(255, 180, 120, 20));
        }
        else if (_vm.IsUnlocked)
        {
            VaultStateText.Text = "Vault: Unlocked";
            VaultBadge.Background = new SolidColorBrush(Color.FromArgb(255, 16, 140, 70));
        }
        else
        {
            VaultStateText.Text = "Vault: Locked";
            VaultBadge.Background = new SolidColorBrush(Color.FromArgb(255, 107, 114, 128));
        }
    }'''

# Find actual method with regex in case of slight differences
m = re.search(r"    private void RefreshVaultBadge\(\)\s*\{.*?\n    \}", t, re.S)
if not m:
    raise SystemExit("RefreshVaultBadge not found")
new_method = '''    private void RefreshVaultStatusText()
    {
        // StatusBarText already shows _vm.Status; prefix a short vault/explorer cue when helpful.
        var core = _vm.Status ?? "";
        if (_vm.Busy && !core.Contains("busy", StringComparison.OrdinalIgnoreCase))
            StatusBarText.Text = "busy — " + core;
        else
            StatusBarText.Text = core;
    }'''
t = t[:m.start()] + new_method.replace("\n", nl) + t[m.end():]

# OnExplorerBadgeClick - keep as internal helper renamed, or wire from path link only.
# Method still referenced? Remove click handler name conflicts - keep method for path link reuse.
# Rename OnExplorerBadgeClick -> keep but it's only used from removed button. Leave method for now
# (orphaned is fine) OR repurpose. Check references.
if "OnExplorerBadgeClick" in t:
    # Leave method; XAML no longer references it. Harmless dead code, or rename.
    t = t.replace("OnExplorerBadgeClick", "OnExplorerConnectOrOpen")
    # No XAML ref now - dead code OK for compile. Actually unused private method may warn.
    # Keep as private method unused - C# allows it.

# Also update any remaining VaultBadge/ExplorerBadge/VaultStateText/ExplorerBadgeText refs
for name in ["VaultBadge", "ExplorerBadge", "VaultStateText", "ExplorerBadgeText", "RefreshVaultBadge"]:
    hits = [i for i,line in enumerate(t.splitlines(),1) if name in line and "OnExplorer" not in line]
    # print remaining
    pass

write_path = p
# verify no remaining badge UI refs that would break compile
bad = []
for name in ["VaultBadge", "ExplorerBadge", "VaultStateText", "ExplorerBadgeText"]:
    if re.search(rf"\b{name}\b", t):
        for i, line in enumerate(t.splitlines(), 1):
            if re.search(rf"\b{name}\b", line):
                bad.append(f"{i}:{line.strip()}")
if bad:
    print("REMAINING BADGE REFS:")
    print("\n".join(bad[:40]))
else:
    print("No badge refs left")

p.write_text(t, encoding="utf-8", newline="")
print("MainWindow.xaml.cs top chrome OK")