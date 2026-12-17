using System.Linq;
using System.Threading.Channels;

namespace CryptoMako.Vault;

/// <summary>
/// Walk cleartext tree → encrypt → parallel put with size-tiered concurrency.
/// Fail-closed: only counts durable after store put succeeds (HTTP 2xx on S3).
/// <para>
/// Transfer mode (<see cref="AppPreferences.BackupTransferMode"/>):
/// <list type="bullet">
/// <item><c>backup</c> (default): put/update only. Never deletes the local source. Never deletes vault extras.</item>
/// <item><c>sync</c>: same puts, then delete remote ciphertext under <c>Backups/&lt;folder&gt;/</c>
/// that is missing from the local tree (fail-closed). Never deletes the local source.</item>
/// </list>
/// </para>
/// </summary>
public sealed class BackupSyncEngine
{
    public const long LargeFileBytes = 32L * 1024 * 1024;
    public const long MediumFileBytes = 256L * 1024;

    /// <summary>
    /// A put fails only when no bytes have moved (cleartext read, ciphertext written, or bytes sent
    /// to the store) for this long. There is no fixed wall-clock cap: a large file that keeps
    /// uploading is never cancelled, however long it takes. Default 120 s.
    /// </summary>
    public TimeSpan PutStallTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>How often byte-level progress inside a file is reported. Default 500 ms (about twice a second).</summary>
    public TimeSpan LiveProgressInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    public sealed class Result
    {
        public int FilesUploaded { get; init; }
        public int FilesSkipped { get; init; }
        public int FilesScanned { get; init; }
        public long BytesUploaded { get; init; }
        public long BytesScanned { get; init; }
        /// <summary>Vault ciphertext items removed in Sync mode. Always 0 in Backup mode.</summary>
        public int FilesDeleted { get; init; }
        /// <summary>Files skipped because they were already in the vault (same cleartext size) with no local index entry.</summary>
        public int FilesSkippedAlreadyInVault { get; init; }
        /// <summary>Puts that failed during the run.</summary>
        public int FilesFailed { get; init; }
    }

    /// <summary>
    /// Skip files that are already in the vault even when the local index has no entry for them
    /// (lost, stale, or written for another vault folder). Default on.
    /// </summary>
    public bool SkipIfAlreadyInVault { get; set; } = true;

    private readonly record struct PendingUpload(
        string AbsolutePath,
        string RelativePath,
        string ParentRelativeDir,
        string FileName,
        long Size,
        DateTimeOffset MtimeUtc);

    public async Task<Result> SyncAsync(
        VaultSession session,
        string localRoot,
        string vaultFolderName,
        AppPreferences preferences,
        BackupSyncExcludes? excludes = null,
        BackupSyncState? syncState = null,
        string? syncStatePath = null,
        IProgress<string>? progress = null,
        IProgress<BackupSyncProgressUpdate>? syncProgress = null,
        bool isSMB = false,
        CancellationToken ct = default,
        UploadBandwidthLimiter? bandwidthLimiter = null)
    {
        excludes ??= new BackupSyncExcludes();
        preferences.ClampSyncWorkers();
        preferences.BackupTransferMode = AppPreferences.NormalizeBackupTransferMode(preferences.BackupTransferMode);
        var isSyncMode = preferences.IsSyncTransferMode;
        syncState ??= string.IsNullOrEmpty(syncStatePath)
            ? new BackupSyncState()
            : BackupSyncState.LoadFromFile(syncStatePath);

        // Preserve UNC roots (do not GetFullPath-mangle \\server\share).
        if (!(localRoot.StartsWith(@"\\", StringComparison.Ordinal) || localRoot.StartsWith("//", StringComparison.Ordinal)))
            localRoot = Path.GetFullPath(localRoot);
        try
        {
            SMBBackupMount.AssertSourceReachable(localRoot, isSMB);
        }
        catch (SMBBackupMount.MountException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        if (!Directory.Exists(localRoot))
            throw new InvalidOperationException(
                "Source folder missing: " + localRoot +
                ". Sync stopped fail-closed (not treated as an empty tree).");

        vaultFolderName = vaultFolderName.Trim().Trim('/');
        if (string.IsNullOrEmpty(vaultFolderName))
            throw new ArgumentException("vaultFolderName is required (scoped Backups/<folder>/ destination).", nameof(vaultFolderName));

        var vaultRoot = "Backups/" + vaultFolderName;
        progress?.Report("ensure " + vaultRoot);
        syncProgress?.Report(new BackupSyncProgressUpdate { Phase = "preparing", CurrentPath = vaultRoot });
        // ConfigureAwait(false): CollectJobs must not run on the WinUI dispatcher
        // (sync EnumerateFiles would freeze the UI on 'Counting local files...').
        var leafDirId = await session.EnsureDirectoryPathAsync(vaultRoot, ct).ConfigureAwait(false);

        // Always live (rate 0 = unlimited). Callers may pass a shared limiter and
        // hot-reload it via ApplyPreferences when Settings are saved mid-Sync.
        var limiter = bandwidthLimiter ?? UploadBandwidthLimiter.Live(preferences);
        var opts = new UnboundedChannelOptions { SingleReader = false, SingleWriter = true };
        var smallCh = Channel.CreateUnbounded<PendingUpload>(opts);
        var mediumCh = Channel.CreateUnbounded<PendingUpload>(opts);
        var largeCh = Channel.CreateUnbounded<PendingUpload>(opts);

        var uploaded = 0;
        long bytes = 0;
        var stateLock = new object();
        var dirCache = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = leafDirId };
        var dirCacheLock = new object();
        double emaRate = 0;
        var filesTotal = 0;
        long bytesTotal = 0;
        // Filled after CollectJobs; WorkerAsync captures these for honest scanned totals.
        var skippedBaseline = 0;
        long skippedBytesBaseline = 0;
        var skippedAlreadyInVault = 0;
        var failedPuts = 0;
        var putsSinceSave = 0;
        var lastSaveUtc = DateTime.UtcNow;
        var filesScannedTotal = 0;
        long bytesScannedTotal = 0;

        // Serialize EnsureDirectoryPathAsync — parallel workers otherwise race-create
        // duplicate Cryptomator dirs for the same cleartext name (and can stall).
        var dirEnsureGate = new SemaphoreSlim(1, 1);
        // In-flight puts and their byte counters, so progress moves within a large file.
        var inFlight = new System.Collections.Concurrent.ConcurrentDictionary<FileByteProgress, byte>();
        var progressThrottle = new ProgressThrottle(LiveProgressInterval);
        string? lastCurrentPath = null;
        // Network speed: only ciphertext bytes read by the store for upload (bytes handed to S3).
        var networkMeter = new SlidingByteRateMeter(TimeSpan.FromSeconds(8));
        long completedNetworkBytes = 0;

        long NetworkBytes()
        {
            long sum;
            lock (stateLock) sum = completedNetworkBytes;
            foreach (var f in inFlight.Keys)
                sum += f.CipherRead;
            return sum;
        }

        bool AnyUploading()
        {
            foreach (var f in inFlight.Keys)
                if (f.UploadStarted) return true;
            return false;
        }

        bool AnyEncrypting()
        {
            foreach (var f in inFlight.Keys)
                if (!f.UploadStarted) return true; // encrypting, or encrypted and waiting for the store to start reading
            return false;
        }

        long ShownBytes()
        {
            long sum;
            lock (stateLock) sum = bytes;
            foreach (var f in inFlight.Keys)
                sum += f.DisplayBytes;
            return Math.Min(sum, Math.Max(bytesTotal, sum));
        }

        // Called from a timer thread about twice a second, never from the transfer hot path.
        void ReportLiveProgress()
        {
            if (syncProgress is null || Volatile.Read(ref filesTotal) == 0)
                return;
            var now = Environment.TickCount64;
            if (!progressThrottle.ShouldEmit(now))
                return;
            var shown = ShownBytes();
            var netRate = networkMeter.Sample(now, NetworkBytes());
            var encryptingOnly = !AnyUploading() && AnyEncrypting();
            lock (stateLock)
                emaRate = encryptingOnly ? 0 : netRate;
            BackupSyncProgressUpdate u;
            lock (stateLock)
            {
                u = new BackupSyncProgressUpdate
                {
                    Phase = "uploading",
                    WalkFinished = true,
                    FilesDone = uploaded,
                    FilesTotal = filesTotal,
                    FilesSkipped = skippedBaseline,
                    FilesFailed = Volatile.Read(ref failedPuts),
                    FilesScanned = filesScannedTotal,
                    BytesDone = Math.Max(bytes, shown),
                    BytesTotal = bytesTotal,
                    BytesScanned = bytesScannedTotal,
                    BytesPerSecond = emaRate,
                    CurrentPath = lastCurrentPath,
                    Encrypting = encryptingOnly,
                };
            }
            syncProgress.Report(u);
        }

        async Task<string> ResolveParentDirIdAsync(string parentRelativeDir)
        {
            lock (dirCacheLock)
            {
                if (dirCache.TryGetValue(parentRelativeDir, out var hit))
                    return hit;
            }

            await dirEnsureGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (dirCacheLock)
                {
                    if (dirCache.TryGetValue(parentRelativeDir, out var hit))
                        return hit;
                }

                var full = string.IsNullOrEmpty(parentRelativeDir)
                    ? vaultRoot
                    : vaultRoot + "/" + parentRelativeDir.Replace('\\', '/');
                var id = await session.EnsureDirectoryPathAsync(full, ct).ConfigureAwait(false);
                lock (dirCacheLock)
                    dirCache[parentRelativeDir] = id;
                return id;
            }
            finally
            {
                dirEnsureGate.Release();
            }
        }

        async Task WorkerAsync(ChannelReader<PendingUpload> reader)
        {
            await foreach (var job in reader.ReadAllAsync(ct))
            {
                ct.ThrowIfCancellationRequested();

                // Surface the in-flight file BEFORE put so UI never looks stuck on N-1/N
                // while the last PutFileAsync is still running (or hung).
                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "uploading",
                    WalkFinished = true,
                    FilesDone = uploaded,
                    FilesTotal = filesTotal,
                    FilesSkipped = skippedBaseline,
                        FilesFailed = Volatile.Read(ref failedPuts),
                    FilesScanned = filesScannedTotal,
                    BytesDone = bytes,
                    BytesTotal = bytesTotal,
                    BytesScanned = bytesScannedTotal,
                    BytesPerSecond = emaRate,
                    CurrentPath = job.RelativePath,
                });
                progress?.Report(job.RelativePath);
                AppLog.Debug($"backup file start: {job.RelativePath} ({job.Size} bytes)");
                var putStarted = DateTime.UtcNow;
                Volatile.Write(ref lastCurrentPath, job.RelativePath);

                var parentId = await ResolveParentDirIdAsync(job.ParentRelativeDir);

                // Stall timeout, not a wall-clock cap: fail closed if the put stops moving bytes,
                // but never cancel a large file that is still uploading (a fixed 120 s cap failed
                // multi-GB videos with "Backup Sync timed out after 120s").
                using var stall = new StallWatch(ct, PutStallTimeout);
                stall.SetObjectSize(job.Size);
                var fileProgress = new FileByteProgress(job.Size);
                inFlight[fileProgress] = 0;
                using var progressScope = TransferProgress.Begin(stall, fileProgress);
                try
                {
                    await session.PutFileAsync(parentId, job.FileName, job.AbsolutePath, stall.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && stall.Stalled)
                {
                    AppLog.Error($"backup file timed out: {job.RelativePath} ({job.Size} bytes, serverWait={stall.InServerWait})");
                    inFlight.TryRemove(fileProgress, out _);
                    Interlocked.Increment(ref failedPuts);
                    throw new TimeoutException(
                        stall.InServerWait
                            ? $"Backup Sync timed out: no response from the server for {stall.ServerWaitLimit.TotalSeconds:0}s on: {job.RelativePath}"
                            : $"Backup Sync timed out: no progress for {stall.Stall.TotalSeconds:0}s on: {job.RelativePath}");
                }
                catch (Exception putEx)
                {
                    if (!ct.IsCancellationRequested)
                        AppLog.Error($"backup file failed: {job.RelativePath} ({job.Size} bytes)", putEx);
                    inFlight.TryRemove(fileProgress, out _);
                    if (!ct.IsCancellationRequested)
                        Interlocked.Increment(ref failedPuts);
                    throw;
                }

                // Pace after bytes are sent so large files are not blocked waiting
                // for a full-file token grant (bucket holds only ~1s of rate).
                // No-op when unlimited; rate can change mid-Sync via Save preferences.
                AppLog.Debug($"backup file uploaded: {job.RelativePath} ({job.Size} bytes, {(DateTime.UtcNow - putStarted).TotalSeconds:0.0}s)");
                await limiter.AcquireAsync(job.Size, ct).ConfigureAwait(false);

                var key = BackupSyncState.Key(vaultFolderName, job.RelativePath);
                BackupSyncProgressUpdate? update = null;
                lock (stateLock)
                {
                    syncState.Files[key] = new BackupFileFingerprint
                    {
                        Size = job.Size,
                        ContentModificationUtcTicks = job.MtimeUtc.UtcTicks,
                    };
                    uploaded++;
                    putsSinceSave++;
                    bytes += job.Size;
                    // Speed is not computed from completed file sizes: a big file finishing inside a
                    // short window invented multi-Gbps readings. The live sampler measures network bytes.
                    completedNetworkBytes += fileProgress.CipherRead;
                    inFlight.TryRemove(fileProgress, out _);
                    update = new BackupSyncProgressUpdate
                    {
                        Phase = "uploading",
                        WalkFinished = true,
                        FilesDone = uploaded,
                        FilesTotal = filesTotal,
                        FilesSkipped = skippedBaseline,
                        FilesFailed = Volatile.Read(ref failedPuts),
                        FilesScanned = filesScannedTotal,
                        BytesDone = bytes,
                        BytesTotal = bytesTotal,
                        BytesScanned = bytesScannedTotal,
                        BytesPerSecond = emaRate,
                        CurrentPath = job.RelativePath,
                        Encrypting = emaRate <= 0 && AnyEncrypting(),
                    };
                }
                if (update is not null)
                    syncProgress?.Report(update);

                // Incremental index save (macOS: every 512 puts or 30 s), so a restart or kill
                // resumes from what was uploaded instead of starting from scratch.
                if (!string.IsNullOrEmpty(syncStatePath))
                {
                    var save = false;
                    lock (stateLock)
                    {
                        if (BackupStatePersistPolicy.ShouldPersist(putsSinceSave, DateTime.UtcNow - lastSaveUtc))
                        {
                            save = true;
                            putsSinceSave = 0;
                            lastSaveUtc = DateTime.UtcNow;
                        }
                    }
                    if (save)
                    {
                        syncState.SaveSnapshotToFile(syncStatePath, stateLock);
                    }
                }
            }
        }

        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = "scanning",
            WalkFinished = false,
            CurrentPath = localRoot,
        });
        // Offload the sync walk so Progress<T> callbacks can marshal to the UI thread.
        var (jobs, skipped, skippedBytes, localFiles) = await Task.Run(
            () => CollectJobs(localRoot, excludes, syncState, vaultFolderName, isSyncMode, syncProgress, isSMB, ct),
            ct).ConfigureAwait(false);
        // Skip-if-exists (default): jobs the local index did not vouch for are compared with the
        // vault listing, one listing per destination directory. A file already in the vault with
        // the same cleartext size is skipped and recorded in the index, so files uploaded by an
        // earlier run that never saved its index (kill, crash, restart) are not uploaded again.
        if (SkipIfAlreadyInVault && jobs.Count > 0)
        {
            var (kept, remoteSkipped, remoteSkippedBytes) = await SkipJobsAlreadyInVaultAsync(
                session, leafDirId, jobs, syncState, vaultFolderName, stateLock, syncProgress, ct).ConfigureAwait(false);
            if (remoteSkipped > 0)
            {
                jobs = kept;
                skipped += remoteSkipped;
                skippedBytes += remoteSkippedBytes;
                skippedAlreadyInVault = remoteSkipped;
                if (!string.IsNullOrEmpty(syncStatePath))
                    syncState.SaveSnapshotToFile(syncStatePath, stateLock);
                progress?.Report($"already in the vault, skipped: {remoteSkipped} files");
            }
        }

        filesTotal = jobs.Count;
        bytesTotal = jobs.Sum(j => j.Size);
        var filesScanned = jobs.Count + skipped;
        var bytesScanned = bytesTotal + skippedBytes;
        // Baselines: percent denominator is bytes/files still to upload (skips excluded).
        skippedBaseline = skipped;
        skippedBytesBaseline = skippedBytes;
        filesScannedTotal = filesScanned;
        bytesScannedTotal = bytesScanned;
        // Empty to-upload set is OK (all skipped / only excluded present). CollectJobs
        // already rejects a tree with zero regular files on disk.
        string startMsg;
        if (filesTotal == 0)
            startMsg = $"All {skipped} files up-to-date";
        else if (skipped > 0)
            startMsg = $"Scan complete — {filesTotal} files, {FormatBytes(bytesTotal)} to upload ({skipped} up-to-date)";
        else
            startMsg = $"Scan complete — {filesTotal} files, {FormatBytes(bytesTotal)} to upload";
        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = filesTotal == 0 ? "done" : "uploading",
            WalkFinished = true,
            FilesDone = 0,
            FilesTotal = filesTotal,
            FilesSkipped = skipped,
            FilesScanned = filesScanned,
            BytesDone = 0,
            BytesTotal = bytesTotal,
            BytesScanned = bytesScanned,
            CurrentPath = startMsg,
        });

        using var liveTimer = new Timer(_ =>
        {
            try { ReportLiveProgress(); } catch { /* progress is best effort */ }
        }, null, LiveProgressInterval, LiveProgressInterval);

        var workers = new List<Task>();
        for (var i = 0; i < preferences.ClampedSmallPutConcurrency; i++)
            workers.Add(Task.Run(() => WorkerAsync(smallCh.Reader), ct));
        for (var i = 0; i < preferences.ClampedMediumPutConcurrency; i++)
            workers.Add(Task.Run(() => WorkerAsync(mediumCh.Reader), ct));
        for (var i = 0; i < preferences.ClampedLargePutConcurrency; i++)
            workers.Add(Task.Run(() => WorkerAsync(largeCh.Reader), ct));

        try
        {
            foreach (var job in jobs)
            {
                ct.ThrowIfCancellationRequested();
                if (job.Size >= LargeFileBytes)
                    await largeCh.Writer.WriteAsync(job, ct);
                else if (job.Size >= MediumFileBytes)
                    await mediumCh.Writer.WriteAsync(job, ct);
                else
                    await smallCh.Writer.WriteAsync(job, ct);
            }
        }
        finally
        {
            smallCh.Writer.Complete();
            mediumCh.Writer.Complete();
            largeCh.Writer.Complete();
        }

        try
        {
            await Task.WhenAll(workers);
        }
        catch
        {
            await liveTimer.DisposeAsync().ConfigureAwait(false);
            // Cancelled or failed mid-run: keep what was uploaded in the index so the next run resumes.
            if (!string.IsNullOrEmpty(syncStatePath))
                syncState.SaveSnapshotToFile(syncStatePath, stateLock);
            throw;
        }
        await liveTimer.DisposeAsync().ConfigureAwait(false);

        var filesDeleted = 0;
        if (isSyncMode)
        {
            syncProgress?.Report(new BackupSyncProgressUpdate
            {
                Phase = "pruning",
                WalkFinished = true,
                FilesDone = uploaded,
                FilesTotal = filesTotal,
                FilesSkipped = skipped,
                FilesScanned = filesScanned,
                BytesDone = bytes,
                BytesTotal = bytesTotal,
                BytesScanned = bytesScanned,
                CurrentPath = $"Comparing vault {vaultRoot}/ to local tree…",
            });
            filesDeleted = await DeleteVaultOrphansAsync(
                session,
                leafDirId,
                localFiles,
                vaultFolderName,
                syncState,
                syncProgress,
                ct).ConfigureAwait(false);
            syncProgress?.Report(new BackupSyncProgressUpdate
            {
                Phase = "pruning",
                WalkFinished = true,
                FilesDone = uploaded,
                FilesTotal = filesTotal,
                FilesSkipped = skipped,
                FilesScanned = filesScanned,
                BytesDone = bytes,
                BytesTotal = bytesTotal,
                BytesScanned = bytesScanned,
                FilesDeleted = filesDeleted,
                CurrentPath = filesDeleted == 0
                    ? "No vault-only files to remove"
                    : $"Removed {filesDeleted} vault-only item(s)",
            });
        }

        if (!string.IsNullOrEmpty(syncStatePath))
            syncState.SaveSnapshotToFile(syncStatePath, stateLock);

        return new Result
        {
            FilesUploaded = uploaded,
            FilesSkipped = skipped,
            FilesScanned = filesScanned,
            BytesUploaded = bytes,
            BytesScanned = bytesScanned,
            FilesDeleted = filesDeleted,
            FilesSkippedAlreadyInVault = skippedAlreadyInVault,
            FilesFailed = failedPuts,
        };
    }


    /// <summary>
    /// Skip-if-exists: drops jobs whose file is already in the vault with the same cleartext size.
    /// Lists each destination directory once (never creates directories). A file whose local index
    /// entry exists but did not match (changed size or mtime) is not skipped here; it is uploaded.
    /// Skipped files are recorded in the index with their current size and mtime.
    /// </summary>
    private static async Task<(List<PendingUpload> Kept, int Skipped, long SkippedBytes)> SkipJobsAlreadyInVaultAsync(
        VaultSession session,
        string vaultRootDirId,
        List<PendingUpload> jobs,
        BackupSyncState syncState,
        string vaultFolderName,
        object stateLock,
        IProgress<BackupSyncProgressUpdate>? syncProgress,
        CancellationToken ct)
    {
        var kept = new List<PendingUpload>(jobs.Count);
        var skipped = 0;
        long skippedBytes = 0;
        var dirIds = new Dictionary<string, string?>(StringComparer.Ordinal) { [""] = vaultRootDirId };
        // Only a few folder listings are kept at a time (jobs are checked grouped by folder), so
        // memory does not grow with the number of folders in the backup.
        var listings = new Dictionary<string, Dictionary<string, VaultNode>>(StringComparer.Ordinal);
        var listingOrder = new Queue<string>();
        const int maxCachedListings = 4;

        async Task<string?> ExistingDirIdAsync(string relDir)
        {
            if (dirIds.TryGetValue(relDir, out var known)) return known;
            var slash = relDir.LastIndexOf('/');
            var parentRel = slash < 0 ? "" : relDir[..slash];
            var name = slash < 0 ? relDir : relDir[(slash + 1)..];
            var parentId = await ExistingDirIdAsync(parentRel).ConfigureAwait(false);
            string? id = null;
            if (parentId is not null)
            {
                var children = await ListingAsync(parentRel, parentId).ConfigureAwait(false);
                if (children.TryGetValue(name, out var node) && node.Kind == NodeKind.Directory && !string.IsNullOrEmpty(node.DirId))
                    id = node.DirId;
            }
            dirIds[relDir] = id;
            return id;
        }

        async Task<Dictionary<string, VaultNode>> ListingAsync(string relDir, string dirId)
        {
            if (listings.TryGetValue(relDir, out var hit)) return hit;
            var map = new Dictionary<string, VaultNode>(StringComparer.Ordinal);
            foreach (var n in await session.ListNodesByDirIdAsync(dirId, ct).ConfigureAwait(false))
                map[n.CleartextName] = n;
            listings[relDir] = map;
            listingOrder.Enqueue(relDir);
            while (listingOrder.Count > maxCachedListings)
                listings.Remove(listingOrder.Dequeue());
            return map;
        }

        // Group jobs by destination folder so each folder is listed once and then dropped.
        jobs.Sort(static (a, b) =>
        {
            var c = string.CompareOrdinal(a.ParentRelativeDir, b.ParentRelativeDir);
            return c != 0 ? c : string.CompareOrdinal(a.RelativePath, b.RelativePath);
        });

        var checkedCount = 0;
        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            var key = BackupSyncState.Key(vaultFolderName, job.RelativePath);
            bool stale;
            lock (stateLock) stale = syncState.Files.ContainsKey(key);
            var skip = false;
            if (!stale)
            {
                try
                {
                    var parentId = await ExistingDirIdAsync(job.ParentRelativeDir).ConfigureAwait(false);
                    if (parentId is not null)
                    {
                        var listing = await ListingAsync(job.ParentRelativeDir, parentId).ConfigureAwait(false);
                        if (listing.TryGetValue(job.FileName, out var node) && node.Kind == NodeKind.File && node.Size is long cipherSize)
                        {
                            var remoteClear = Cryptor.EstimateCleartextSize(cipherSize);
                            skip = remoteClear == job.Size;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // Listing failed: fall back to uploading (never skip on uncertainty).
                    skip = false;
                }
            }
            if (skip)
            {
                skipped++;
                skippedBytes += job.Size;
                lock (stateLock)
                {
                    syncState.Files[key] = new BackupFileFingerprint
                    {
                        Size = job.Size,
                        ContentModificationUtcTicks = job.MtimeUtc.UtcTicks,
                    };
                }
            }
            else
            {
                kept.Add(job);
            }
            checkedCount++;
            if (checkedCount % 200 == 0)
            {
                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "scanning",
                    WalkFinished = false,
                    FilesSkipped = skipped,
                    CurrentPath = $"Checking the vault for files already uploaded… {checkedCount}/{jobs.Count}",
                });
            }
        }
        return (kept, skipped, skippedBytes);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var u = -1;
        do { v /= 1024; u++; } while (v >= 1024 && u < units.Length - 1);
        return $"{v:0.##} {units[u]}";
    }

    /// <summary>
    /// Sync mode only: delete remote ciphertext under this source's vault folder that
    /// has no matching local path present on disk (including excluded/hidden).
    /// Never touches the local source tree. Fail-closed.
    /// Scope is <c>Backups/&lt;folder&gt;/</c> only (leafDirId); never vault root.
    /// </summary>
    private static async Task<int> DeleteVaultOrphansAsync(
        VaultSession session,
        string rootDirId,
        HashSet<string> localFiles,
        string vaultFolderName,
        BackupSyncState syncState,
        IProgress<BackupSyncProgressUpdate>? syncProgress,
        CancellationToken ct)
    {
        static bool HasLocalUnder(HashSet<string> locals, string relDir)
        {
            // Source vault root always stays; only prune children.
            if (string.IsNullOrEmpty(relDir)) return true;
            if (locals.Contains(relDir)) return true;
            var prefix = relDir + "/";
            foreach (var path in locals)
            {
                if (path.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        async Task<int> PruneAsync(string dirId, string relPrefix)
        {
            ct.ThrowIfCancellationRequested();
            var children = await session.ListNodesByDirIdAsync(dirId, ct).ConfigureAwait(false);
            var deleted = 0;
            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                var childRel = string.IsNullOrEmpty(relPrefix)
                    ? child.CleartextName
                    : relPrefix + "/" + child.CleartextName;
                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "pruning",
                    CurrentPath = childRel,
                    FilesDeleted = deleted,
                });

                switch (child.Kind)
                {
                    case NodeKind.File:
                    case NodeKind.Symlink:
                        if (!localFiles.Contains(childRel) && !VaultSession.IsConflictCopyName(child.CleartextName))
                        {
                            // Remote ObjectStore ciphertext delete only — never local source.
                            await session.DeleteFileAsync(child, ct).ConfigureAwait(false);
                            syncState.RemoveUnder(vaultFolderName, childRel, isDirectory: false);
                            deleted++;
                        }
                        break;
                    case NodeKind.Directory:
                        if (string.IsNullOrEmpty(child.DirId))
                            continue;
                        if (!HasLocalUnder(localFiles, childRel))
                        {
                            // Entire subtree is vault-only under this source folder.
                            await session.DeleteDirectoryAsync(child, recursive: true, ct)
                                .ConfigureAwait(false);
                            syncState.RemoveUnder(vaultFolderName, childRel, isDirectory: true);
                            deleted++;
                        }
                        else
                        {
                            deleted += await PruneAsync(child.DirId, childRel).ConfigureAwait(false);
                        }
                        break;
                }
            }
            return deleted;
        }

        return await PruneAsync(rootDirId, "").ConfigureAwait(false);
    }

    private static (List<PendingUpload> Jobs, int Skipped, long SkippedBytes, HashSet<string> LocalFiles) CollectJobs(
        string localRoot,
        BackupSyncExcludes excludes,
        BackupSyncState syncState,
        string vaultFolderName,
        bool isSyncMode,
        IProgress<BackupSyncProgressUpdate>? syncProgress = null,
        bool isSMB = false,
        CancellationToken ct = default)
    {
        var jobs = new List<PendingUpload>();
        var localFiles = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;
        long skippedBytes = 0;
        var scanned = 0;
        long scannedBytes = 0;
        var presentRegularFiles = 0;
        var sinceUi = 0;
        var sinceVolumeCheck = 0;
        var lastUi = System.Diagnostics.Stopwatch.StartNew();
        var rootFull = (
                localRoot.StartsWith(@"\\", StringComparison.Ordinal) || localRoot.StartsWith("//", StringComparison.Ordinal)
                    ? localRoot
                    : Path.GetFullPath(localRoot)
            ).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            SMBBackupMount.AssertSourceReachable(localRoot, isSMB);
        }
        catch (SMBBackupMount.MountException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        // IgnoreInaccessible + skip ReparsePoint: home-folder junctions must not abort
        // the walk. Sync mode includes Hidden so present excluded/hidden files are
        // retained for orphan prune (not uploaded). Backup skips Hidden at enum time.
        var attrsToSkip = FileAttributes.System | FileAttributes.ReparsePoint;
        if (!isSyncMode)
            attrsToSkip |= FileAttributes.Hidden;
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = attrsToSkip,
            ReturnSpecialDirectories = false,
        };
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFiles(localRoot, "*", enumOpts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            if (isSMB || SMBBackupMount.LooksLikeNetworkPath(localRoot))
                throw new InvalidOperationException(SMBBackupMount.VolumeLostMessage(localRoot), ex);
            throw;
        }
        foreach (var path in entries)
        {
            ct.ThrowIfCancellationRequested();
            sinceVolumeCheck++;
            if (sinceVolumeCheck >= 200)
            {
                sinceVolumeCheck = 0;
                try { SMBBackupMount.AssertSourceReachable(localRoot, isSMB); }
                catch (SMBBackupMount.MountException ex)
                {
                    throw new InvalidOperationException(ex.Message, ex);
                }
            }
            string rel;
            try
            {
                rel = BackupRelativePath.Make(path, rootFull);
            }
            catch (BackupRelativePath.NotUnderRootException)
            {
                // Fail closed: a path outside the source root aborts the scan
                // (no lastPathComponent fallback) so prune keys stay honest.
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { SMBBackupMount.AssertSourceReachable(localRoot, isSMB); }
                catch (SMBBackupMount.MountException mex)
                {
                    throw new InvalidOperationException(mex.Message, mex);
                }
                throw new InvalidOperationException(SMBBackupMount.VolumeLostMessage(localRoot), ex);
            }

            FileInfo info;
            long length;
            DateTimeOffset mtime;
            FileAttributes attrs;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                length = info.Length;
                mtime = info.LastWriteTimeUtc;
                attrs = info.Attributes;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                continue;
            }

            var name = Path.GetFileName(path);
            var parts = rel.Split('/');
            var isHidden = name.StartsWith('.')
                || attrs.HasFlag(FileAttributes.Hidden)
                || parts.Any(p => p.StartsWith('.'));
            var isExcluded = excludes.ShouldSkipFile(name) || excludes.ShouldSkipRelativePath(rel);
            // Directory-name excludes on ancestor segments.
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (excludes.ShouldSkipDirectory(parts[i]))
                {
                    isExcluded = true;
                    break;
                }
            }

            var disposition = BackupSyncPresentSetPolicy.Disposition(isHidden, isExcluded);
            presentRegularFiles++;
            if (BackupSyncPresentSetPolicy.RetainInPruneAllowSet(isSyncMode, pathPresentOnDisk: true))
                localFiles.Add(rel);

            // Excluded / hidden: present for prune, never uploaded / never counted as scanned for upload.
            if (disposition != BackupSyncScanDisposition.PresentUploadEligible)
                continue;

            scanned++;
            scannedBytes += length;
            sinceUi++;
            // First file immediately; then ~10Hz or every 25 files (macOS live-name parity).
            if (scanned == 1 || sinceUi >= 25 || lastUi.ElapsedMilliseconds >= 100)
            {
                sinceUi = 0;
                lastUi.Restart();
                syncProgress?.Report(new BackupSyncProgressUpdate
                {
                    Phase = "scanning",
                    WalkFinished = false,
                    FilesScanned = scanned,
                    BytesScanned = scannedBytes,
                    CurrentPath = rel,
                });
            }

            // Local fingerprint only — no vault LIST during the scan.
            var key = BackupSyncState.Key(vaultFolderName, rel);
            if (syncState.Files.TryGetValue(key, out var fp) && fp.Matches(length, mtime))
            {
                skipped++;
                skippedBytes += length;
                continue;
            }

            var parentRel = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            if (parentRel == ".") parentRel = "";
            jobs.Add(new PendingUpload(path, rel, parentRel, name, length, mtime));
        }

        syncProgress?.Report(new BackupSyncProgressUpdate
        {
            Phase = "scanning",
            WalkFinished = false,
            FilesScanned = scanned,
            BytesScanned = scannedBytes,
            CurrentPath = scanned == 0
                ? localRoot
                : $"Scan complete - {scanned} files",
        });
        if (presentRegularFiles == 0)
            throw new InvalidOperationException(
                "No regular files found under backup source: " + localRoot);
        return (jobs, skipped, skippedBytes, localFiles);
    }
}
