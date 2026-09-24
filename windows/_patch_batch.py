from pathlib import Path
import re

p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.App\MainViewModel.cs")
t = p.read_text(encoding="utf-8")

old = '    private string _backupSourcesSummary = "(none)";'
new = '''    private string _backupSourcesSummary = "(none)";
    private string _backupOverlapWarning = "";'''
if old not in t:
    raise SystemExit("vm field missing")
t = t.replace(old, new, 1)

old = '''    public string BackupSourcesSummary
    {
        get => _backupSourcesSummary;
        private set { if (_backupSourcesSummary != value) { _backupSourcesSummary = value; OnPropertyChanged(); } }
    }'''
new = '''    public string BackupSourcesSummary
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

    public bool HasBackupOverlapWarning => !string.IsNullOrEmpty(BackupOverlapWarning);'''
if old not in t:
    raise SystemExit("vm summary prop missing")
t = t.replace(old, new, 1)

m = re.search(r"    private void RefreshBackupSourcesSummary\(\)\r?\n    \{.*?\r?\n    \}", t, re.S)
if not m:
    raise SystemExit("refresh method missing")
new_refresh = '''    private void RefreshBackupSourcesSummary()
    {
        if (BackupSources.Sources.Count == 0)
            BackupSourcesSummary = "(none)";
        else
            BackupSourcesSummary = string.Join("\\n",
                BackupSources.Sources.Select(s => $"• {s.VaultFolderName} ← {s.Path}"));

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
    }'''
# fix the join newline - we want actual \n in C# source as "\\n" inside string.Join("\n", ...)
new_refresh = new_refresh.replace('string.Join("\\\\n",', 'string.Join("\\n",')
t = t[:m.start()] + new_refresh + t[m.end():]
p.write_text(t, encoding="utf-8")
print("MainViewModel OK")
print("overlap prop present:", "BackupOverlapWarning" in t)
