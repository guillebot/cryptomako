    private static (List<PendingUpload> Jobs, int Skipped, long SkippedBytes) CollectJobs(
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
        var lastUi = System.Diagnostics.Stopwatch.StartNew();
        var rootFull = localRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Non-recursive enum per directory so we can prune excluded / dot / reparse dirs
        // instead of EnumerateFiles(AllDirectories) which silently walks AppData/node_modules
        // for minutes with zero progress (UI stuck on "Counting local files...").
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        void MaybeReport(string currentPath, bool force = false)
        {
            sinceUi++;
            if (force || scanned == 1 || sinceUi >= 25 || lastUi.ElapsedMilliseconds >= 100)
            {
                sinceUi = 0;
                lastUi.Restart();
                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "scanning",
                    FilesScanned = scanned,
                    BytesScanned = scannedBytes,
                    CurrentPath = currentPath,
                });
            }
        }

        // Immediate heartbeat so the Backup tab never sits on a blank Counting label.
        MaybeReport(localRoot, force: true);

        var dirs = new Stack<string>();
        dirs.Push(localRoot);
        while (dirs.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = dirs.Pop();
            var dirRel = dir.Length <= rootFull.Length
                ? ""
                : Path.GetRelativePath(rootFull, dir).Replace('\\', '/');
            if (dirRel == ".") dirRel = "";
            MaybeReport(string.IsNullOrEmpty(dirRel) ? "." : dirRel + "/");

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", enumOpts);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(rootFull, path).Replace('\\', '/');
                var leaf = Path.GetFileName(path);
                if (leaf.StartsWith('.')) continue;
                if (excludes.ShouldSkipFile(leaf)) continue;

                FileInfo info;
                long length;
                DateTimeOffset mtime;
                try
                {
                    info = new FileInfo(path);
                    if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    length = info.Length;
                    mtime = info.LastWriteTimeUtc;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    continue;
                }

                scanned++;
                scannedBytes += length;
                MaybeReport(rel);

                var key = BackupSyncState.Key(vaultFolderName, rel);
                if (syncState.Files.TryGetValue(key, out var fp) && fp.Matches(length, mtime))
                {
                    skipped++;
                    skippedBytes += length;
                    continue;
                }

                var parentRel = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
                if (parentRel == ".") parentRel = "";
                jobs.Add(new PendingUpload(path, rel, parentRel, leaf, length, mtime));
            }

            IEnumerable<string> subdirs;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir, "*", enumOpts);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                // Prune: never descend into dot-dirs or BackupSyncExcludes directoryNames.
                if (name.StartsWith('.')) continue;
                if (excludes.ShouldSkipDirectory(name)) continue;
                try
                {
                    var attrs = File.GetAttributes(sub);
                    if (attrs.HasFlag(FileAttributes.ReparsePoint)
                        || attrs.HasFlag(FileAttributes.Hidden)
                        || attrs.HasFlag(FileAttributes.System))
                        continue;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    continue;
                }
                dirs.Push(sub);
            }
        }

        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = "scanning",
            FilesScanned = scanned,
            BytesScanned = scannedBytes,
            CurrentPath = scanned == 0
                ? localRoot
                : $"Scan complete - {scanned} files",
        });
        return (jobs, skipped, skippedBytes);
    }
}
