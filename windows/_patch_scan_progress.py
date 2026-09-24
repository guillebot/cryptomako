from pathlib import Path

# --- BackupSyncEngine CollectJobs progress ---
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Vault\BackupSyncEngine.cs")
t = p.read_text(encoding="utf-8")

old = """        syncProgress?.Report(new BackupSyncProgressUpdate { Phase = \"scanning\", CurrentPath = localRoot });
        var (jobs, skipped, skippedBytes) = CollectJobs(localRoot, excludes, syncState, vaultFolderName);"""
new = """        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = \"scanning\",
            CurrentPath = localRoot,
        });
        var (jobs, skipped, skippedBytes) = CollectJobs(
            localRoot, excludes, syncState, vaultFolderName, syncProgress, ct);"""
if old not in t:
    raise SystemExit("CollectJobs call site missing")
t = t.replace(old, new, 1)

old = """    private static (List<PendingUpload> Jobs, int Skipped, long SkippedBytes) CollectJobs(
        string localRoot,
        BackupSyncExcludes excludes,
        BackupSyncState syncState,
        string vaultFolderName)
    {
        var jobs = new List<PendingUpload>();
        var skipped = 0;
        long skippedBytes = 0;
        var rootFull = localRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var path in Directory.EnumerateFiles(localRoot, \"*\", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(rootFull, path).Replace('\\\\', '/');
            var parts = rel.Split('/');
            var hide = false;
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].StartsWith('.')) { hide = true; break; }
                if (i < parts.Length - 1 && excludes.ShouldSkipDirectory(parts[i])) { hide = true; break; }
            }
            if (hide) continue;
            if (excludes.ShouldSkipRelativePath(rel)) continue;

            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;

            var mtime = info.LastWriteTimeUtc;
            var key = BackupSyncState.Key(vaultFolderName, rel);
            if (syncState.Files.TryGetValue(key, out var fp) && fp.Matches(info.Length, mtime))
            {
                skipped++;
                skippedBytes += info.Length;
                continue;
            }

            var parentRel = Path.GetDirectoryName(rel)?.Replace('\\\\', '/') ?? \"\";
            if (parentRel == \".\") parentRel = \"\";
            jobs.Add(new PendingUpload(path, rel, parentRel, Path.GetFileName(path), info.Length, mtime));
        }
        return (jobs, skipped, skippedBytes);
    }
}"""

# Fix escapes for actual file content
old = old.replace("\\\\", "\\").replace('\\"', '"')
# Wait - the file uses normal C# with \" only in my string. Let me use raw from file.

new_collect = r'''    private static (List<PendingUpload> Jobs, int Skipped, long SkippedBytes) CollectJobs(
        string localRoot,
        BackupSyncExcludes excludes,
        BackupSyncState syncState,
        string vaultFolderName,
        IProgress<BackupSyncProgressUpdate>? syncProgress = null,
        CancellationToken ct = default)
    {
        var jobs = new List<PendingUpload>();
        var skipped = 0;
        long skippedBytes = 0;
        var scanned = 0;
        long scannedBytes = 0;
        var sinceUi = 0;
        var rootFull = localRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var path in Directory.EnumerateFiles(localRoot, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(rootFull, path).Replace('\\', '/');
            var parts = rel.Split('/');
            var hide = false;
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].StartsWith('.')) { hide = true; break; }
                if (i < parts.Length - 1 && excludes.ShouldSkipDirectory(parts[i])) { hide = true; break; }
            }
            if (hide) continue;
            if (excludes.ShouldSkipRelativePath(rel)) continue;

            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;

            scanned++;
            scannedBytes += info.Length;
            sinceUi++;
            // macOS parity: throttle UI (~every 25 regular files) so huge trees stay responsive.
            if (sinceUi >= 25)
            {
                sinceUi = 0;
                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "scanning",
                    FilesScanned = scanned,
                    FilesDone = scanned,
                    FilesTotal = scanned,
                    BytesScanned = scannedBytes,
                    BytesDone = scannedBytes,
                    BytesTotal = scannedBytes,
                    CurrentPath = rel,
                });
            }

            var mtime = info.LastWriteTimeUtc;
            var key = BackupSyncState.Key(vaultFolderName, rel);
            if (syncState.Files.TryGetValue(key, out var fp) && fp.Matches(info.Length, mtime))
            {
                skipped++;
                skippedBytes += info.Length;
                continue;
            }

            var parentRel = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            if (parentRel == ".") parentRel = "";
            jobs.Add(new PendingUpload(path, rel, parentRel, Path.GetFileName(path), info.Length, mtime));
        }

        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = "scanning",
            FilesScanned = scanned,
            FilesDone = scanned,
            FilesTotal = scanned,
            BytesScanned = scannedBytes,
            BytesDone = scannedBytes,
            BytesTotal = scannedBytes,
            CurrentPath = scanned == 0
                ? localRoot
                : $"Scan complete — {scanned} files",
        });
        return (jobs, skipped, skippedBytes);
    }
}
'''

import re
m = re.search(
    r"    private static \(List<PendingUpload> Jobs, int Skipped, long SkippedBytes\) CollectJobs\([\s\S]*?\n    \}\n\}\s*\Z",
    t,
)
if not m:
    raise SystemExit("CollectJobs method not found at EOF")
t = t[:m.start()] + new_collect
p.write_text(t, encoding="utf-8", newline="")
print("CollectJobs OK")

# --- ApplyBackupProgress scanning verbosity ---
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.App\MainViewModel.cs")
t = p.read_text(encoding="utf-8")
old = """        else if (u.FilesScanned > 0)
        {
            BackupProgressLabel = u.FilesSkipped >= u.FilesScanned
                ? $\"All {u.FilesSkipped} files up-to-date - {FormatBytes(u.BytesScanned)}\"
                : $\"Scanned {u.FilesScanned} files...\";
        }
        else if (u.Phase == \"scanning\")
            BackupProgressLabel = \"Counting local files...\";
        else
            BackupProgressLabel = string.IsNullOrWhiteSpace(u.CurrentPath) ? u.Phase : u.CurrentPath;"""
# normalize from actual file
old = '''        else if (u.FilesScanned > 0)
        {
            BackupProgressLabel = u.FilesSkipped >= u.FilesScanned
                ? $"All {u.FilesSkipped} files up-to-date - {FormatBytes(u.BytesScanned)}"
                : $"Scanned {u.FilesScanned} files...";
        }
        else if (u.Phase == "scanning")
            BackupProgressLabel = "Counting local files...";
        else
            BackupProgressLabel = string.IsNullOrWhiteSpace(u.CurrentPath) ? u.Phase : u.CurrentPath;'''

new = '''        else if (u.Phase == "scanning")
        {
            // macOS parity: "N files — bytes found so far" + current path while counting.
            if (u.FilesScanned > 0)
                BackupProgressLabel =
                    $"Counting local files... — {u.FilesScanned} files — {FormatBytes(u.BytesScanned)} found so far";
            else
                BackupProgressLabel = "Counting local files...";
        }
        else if (u.FilesScanned > 0)
        {
            BackupProgressLabel = u.FilesSkipped >= u.FilesScanned
                ? $"All {u.FilesSkipped} files up-to-date - {FormatBytes(u.BytesScanned)}"
                : $"Scanned {u.FilesScanned} files...";
        }
        else
            BackupProgressLabel = string.IsNullOrWhiteSpace(u.CurrentPath) ? u.Phase : u.CurrentPath;'''

if old not in t:
    raise SystemExit("ApplyBackupProgress branch missing")
t = t.replace(old, new, 1)
p.write_text(t, encoding="utf-8", newline="")
print("ApplyBackupProgress OK")