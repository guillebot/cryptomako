from pathlib import Path
p = Path("windows/src/CryptoMako.Vault/BackupSyncEngine.cs")
text = p.read_text(encoding="utf-8")

# 1) Worker pre-put progress
old1 = """                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "uploading",
                    FilesDone = uploaded,
                    FilesTotal = filesTotal,
                    BytesDone = bytes,
                    BytesTotal = bytesTotal,
                    BytesPerSecond = emaRate,
                    CurrentPath = job.RelativePath,
                });"""
new1 = """                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "uploading",
                    FilesDone = skippedBaseline + uploaded,
                    FilesTotal = filesScannedTotal,
                    FilesSkipped = skippedBaseline,
                    FilesScanned = filesScannedTotal,
                    BytesDone = skippedBytesBaseline + bytes,
                    BytesTotal = bytesScannedTotal,
                    BytesScanned = bytesScannedTotal,
                    BytesPerSecond = emaRate,
                    CurrentPath = job.RelativePath,
                });"""

old2 = """                    update = new BackupSyncProgressUpdate
                    {
                        Phase = "uploading",
                        FilesDone = uploaded,
                        FilesTotal = filesTotal,
                        BytesDone = bytes,
                        BytesTotal = bytesTotal,
                        BytesPerSecond = emaRate,
                        CurrentPath = job.RelativePath,
                    };"""
new2 = """                    update = new BackupSyncProgressUpdate
                    {
                        Phase = "uploading",
                        FilesDone = skippedBaseline + uploaded,
                        FilesTotal = filesScannedTotal,
                        FilesSkipped = skippedBaseline,
                        FilesScanned = filesScannedTotal,
                        BytesDone = skippedBytesBaseline + bytes,
                        BytesTotal = bytesScannedTotal,
                        BytesScanned = bytesScannedTotal,
                        BytesPerSecond = emaRate,
                        CurrentPath = job.RelativePath,
                    };"""

old3 = """        syncProgress?.Report(new BackupSyncProgressUpdate { Phase = "scanning", CurrentPath = localRoot });
        var (jobs, skipped, skippedBytes) = CollectJobs(localRoot, excludes, syncState, vaultFolderName);
        filesTotal = jobs.Count;
        bytesTotal = jobs.Sum(j => j.Size);
        var filesScanned = jobs.Count + skipped;
        var bytesScanned = bytesTotal + skippedBytes;
        if (filesScanned == 0)
            throw new InvalidOperationException(
                "No regular files found under backup source: " + localRoot);
        string startMsg;
        if (filesTotal == 0)
            startMsg = $"All {skipped} files up-to-date";
        else if (skipped > 0)
            startMsg = $"Starting upload? ({skipped} already up-to-date)";
        else
            startMsg = "Starting upload?";
        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = filesTotal == 0 ? "done" : "uploading",
            FilesDone = filesTotal == 0 ? skipped : 0,
            FilesTotal = filesTotal == 0 ? skipped : filesTotal,
            FilesSkipped = skipped,
            FilesScanned = filesScanned,
            BytesDone = filesTotal == 0 ? bytesScanned : 0,
            BytesTotal = filesTotal == 0 ? bytesScanned : bytesTotal,
            BytesScanned = bytesScanned,
            CurrentPath = startMsg,
        });
"""

# Also try with ASCII ellipsis already present
old3b = old3.replace("Starting upload?", "Starting upload...")

new3 = """        syncProgress?.Report(new BackupSyncProgressUpdate { Phase = "scanning", CurrentPath = localRoot });
        var (jobs, skipped, skippedBytes) = CollectJobs(localRoot, excludes, syncState, vaultFolderName);
        filesTotal = jobs.Count;
        bytesTotal = jobs.Sum(j => j.Size);
        var filesScanned = jobs.Count + skipped;
        var bytesScanned = bytesTotal + skippedBytes;
        // Baselines for worker closures: progress denominator = all scanned regular files.
        var skippedBaseline = skipped;
        var skippedBytesBaseline = skippedBytes;
        var filesScannedTotal = filesScanned;
        var bytesScannedTotal = bytesScanned;
        if (filesScanned == 0)
            throw new InvalidOperationException(
                "No regular files found under backup source: " + localRoot);
        string startMsg;
        if (filesTotal == 0)
            startMsg = $"All {skipped} files up-to-date";
        else if (skipped > 0)
            startMsg = $"Starting upload... ({skipped} already up-to-date)";
        else
            startMsg = "Starting upload...";
        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = filesTotal == 0 ? "done" : "uploading",
            FilesDone = skipped,
            FilesTotal = filesScanned,
            FilesSkipped = skipped,
            FilesScanned = filesScanned,
            BytesDone = filesTotal == 0 ? bytesScanned : skippedBytes,
            BytesTotal = bytesScanned,
            BytesScanned = bytesScanned,
            CurrentPath = startMsg,
        });
"""

# Declare baselines early (before WorkerAsync) so captures are valid
old_decl = """        var filesTotal = 0;
        long bytesTotal = 0;
"""
new_decl = """        var filesTotal = 0;
        long bytesTotal = 0;
        // Filled after CollectJobs; WorkerAsync captures these for honest scanned totals.
        var skippedBaseline = 0;
        long skippedBytesBaseline = 0;
        var filesScannedTotal = 0;
        long bytesScannedTotal = 0;
"""

for name, old, new in [("decl", old_decl, new_decl), ("pre", old1, new1), ("post", old2, new2)]:
    if old not in text:
        raise SystemExit(f"MISSING {name}")
    text = text.replace(old, new, 1)
    print("replaced", name)

if old3 in text:
    text = text.replace(old3, new3, 1)
    print("replaced scan (question)")
elif old3b in text:
    text = text.replace(old3b, new3, 1)
    print("replaced scan (ellipsis)")
else:
    # show nearby
    i = text.find('Phase = "scanning"')
    raise SystemExit("MISSING scan block near: " + repr(text[i:i+300]))

# new3 redeclares skippedBaseline etc - change to assignments only in scan block
text = text.replace(
"""        // Baselines for worker closures: progress denominator = all scanned regular files.
        var skippedBaseline = skipped;
        var skippedBytesBaseline = skippedBytes;
        var filesScannedTotal = filesScanned;
        var bytesScannedTotal = bytesScanned;
""",
"""        // Baselines for worker closures: progress denominator = all scanned regular files.
        skippedBaseline = skipped;
        skippedBytesBaseline = skippedBytes;
        filesScannedTotal = filesScanned;
        bytesScannedTotal = bytesScanned;
""",
1)

p.write_text(text, encoding="utf-8", newline="\n")
print("OK engine")
