from pathlib import Path
p = Path(r"C:/Users/guill/dev/cryptomako/windows/src/CryptoMako.Vault/BackupSyncEngine.cs")
text = p.read_text(encoding="utf-8")

# Fix worker progress to report scanned totals (skipped already done).
old_worker_pre = """                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "uploading",
                    FilesDone = uploaded,
                    FilesTotal = filesTotal,
                    BytesDone = bytes,
                    BytesTotal = bytesTotal,
                    BytesPerSecond = emaRate,
                    CurrentPath = job.RelativePath,
                });"""

new_worker_pre = """                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "uploading",
                    FilesDone = skipped + uploaded,
                    FilesTotal = filesScannedTotal,
                    FilesSkipped = skipped,
                    FilesScanned = filesScannedTotal,
                    BytesDone = skippedBytesTotal + bytes,
                    BytesTotal = bytesScannedTotal,
                    BytesScanned = bytesScannedTotal,
                    BytesPerSecond = emaRate,
                    CurrentPath = job.RelativePath,
                });"""

old_worker_post = """                    update = new BackupSyncProgressUpdate
                    {
                        Phase = "uploading",
                        FilesDone = uploaded,
                        FilesTotal = filesTotal,
                        BytesDone = bytes,
                        BytesTotal = bytesTotal,
                        BytesPerSecond = emaRate,
                        CurrentPath = job.RelativePath,
                    };"""

new_worker_post = """                    update = new BackupSyncProgressUpdate
                    {
                        Phase = "uploading",
                        FilesDone = skipped + uploaded,
                        FilesTotal = filesScannedTotal,
                        FilesSkipped = skipped,
                        FilesScanned = filesScannedTotal,
                        BytesDone = skippedBytesTotal + bytes,
                        BytesTotal = bytesScannedTotal,
                        BytesScanned = bytesScannedTotal,
                        BytesPerSecond = emaRate,
                        CurrentPath = job.RelativePath,
                    };"""

# Find the CollectJobs / start progress block by markers
start = text.find('syncProgress?.Report(new BackupSyncProgressUpdate { Phase = "scanning"')
if start < 0:
    raise SystemExit("scanning marker not found")
end = text.find("var workers = new List<Task>();", start)
if end < 0:
    raise SystemExit("workers marker not found")

new_scan = '''syncProgress?.Report(new BackupSyncProgressUpdate { Phase = "scanning", CurrentPath = localRoot });
        var (jobs, skipped, skippedBytes) = CollectJobs(localRoot, excludes, syncState, vaultFolderName);
        filesTotal = jobs.Count;
        bytesTotal = jobs.Sum(j => j.Size);
        var filesScanned = jobs.Count + skipped;
        var bytesScanned = bytesTotal + skippedBytes;
        // Capture for worker closures: denominator is always scanned regular files (upload + up-to-date).
        var filesScannedTotal = filesScanned;
        var bytesScannedTotal = bytesScanned;
        var skippedBytesTotal = skippedBytes;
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
            // Honest totals: progress is against scanned regular files, not upload-queue only.
            FilesDone = filesTotal == 0 ? skipped : skipped,
            FilesTotal = filesScanned,
            FilesSkipped = skipped,
            FilesScanned = filesScanned,
            BytesDone = filesTotal == 0 ? bytesScanned : skippedBytes,
            BytesTotal = bytesScanned,
            BytesScanned = bytesScanned,
            CurrentPath = startMsg,
        });

        '''

if old_worker_pre not in text:
    raise SystemExit("old_worker_pre not found")
if old_worker_post not in text:
    raise SystemExit("old_worker_post not found")

text = text.replace(old_worker_pre, new_worker_pre, 1)
text = text.replace(old_worker_post, new_worker_post, 1)
text = text[:start] + new_scan + text[end:]
p.write_text(text, encoding="utf-8", newline="\n")
print("BackupSyncEngine.cs patched OK")
