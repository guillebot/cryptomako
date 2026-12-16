using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CryptoMako.Vault;
using Microsoft.Win32.SafeHandles;
using Vanara.PInvoke;
using static Vanara.PInvoke.CldApi;

namespace CryptoMako.CfApi;

/// <summary>
/// New local items under the sync root (files and folders created in Explorer, copied in, or
/// saved by apps). CfAPI only sends NOTIFY_FILE_CLOSE / DELETE / RENAME for placeholders, so a
/// brand-new local file or folder never reached the vault: it stayed on this PC only, was not
/// counted as pending, and a new folder whose name already existed in the vault hid the vault's
/// copy (remote children never appeared).
/// <para>
/// A watcher queues new paths; a single worker uploads them (parents first) and converts each
/// to an in-sync placeholder:
/// - folder missing in the vault: created; folder already in the vault: linked (no failure, no
///   duplicate), on-demand population enabled and the vault's children seeded next to the local ones;
/// - file missing in the vault: uploaded create-only;
/// - file already in the vault with the same content: linked;
/// - file already in the vault with different content (or a folder by that name): the vault copy
///   is kept and ours is uploaded as "name (Conflict from PC YYYY-MM-DD HHmm).ext" (the shared
///   conflict rule), the local file is renamed to match, and the vault's copy reappears as a placeholder.
/// Items still queued count as <see cref="PendingUploads"/> and are listed in <see cref="DirtyFiles"/>,
/// so "Remove from this PC when locked" preserves them instead of dropping them.
/// </para>
/// </summary>
public sealed partial class CloudFilesProvider
{
    /// <summary>Optional diagnostics sink (tests, app log). Never receives file contents or secrets.</summary>
    public static Action<string>? DiagnosticLog { get; set; }

    /// <summary>How long a new path must be quiet (no further writes) before it is uploaded.</summary>
    public TimeSpan LocalChangeQuietPeriod { get; set; } = TimeSpan.FromMilliseconds(750);

    private FileSystemWatcher? _localWatcher;
    private CancellationTokenSource? _localCts;
    private Task? _localWorker;
    private readonly SemaphoreSlim _localGate = new(1, 1);
    private readonly SemaphoreSlim _localSignal = new(0, int.MaxValue);
    // Queued local paths → time of the last event; failure counts drive the retry backoff.
    private readonly ConcurrentDictionary<string, DateTime> _localQueue = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _localFailures = new(StringComparer.OrdinalIgnoreCase);
    // Last content known to match the vault per vault path (hydrated or uploaded): SHA-256 hex.
    private readonly ConcurrentDictionary<string, string> _syncedHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _writeBackLocks = new(StringComparer.Ordinal);

    /// <summary>New local items not yet in the vault (absolute paths), queued for upload.</summary>
    public IReadOnlyList<string> PendingLocalItems => _localQueue.Keys.ToList();

    internal static void Diag(string line)
    {
        try { DiagnosticLog?.Invoke(line); } catch { /* never throw from diag */ }
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private SemaphoreSlim WriteBackLockFor(string vaultPath) =>
        _writeBackLocks.GetOrAdd(NormalizeVaultCleartextPath(vaultPath), _ => new SemaphoreSlim(1, 1));

    private void RememberSynced(string vaultPath, byte[] clear) =>
        _syncedHashes[NormalizeVaultCleartextPath(vaultPath)] = Sha256Hex(clear);

    private void ForgetSynced(string? vaultPath)
    {
        if (string.IsNullOrWhiteSpace(vaultPath)) return;
        var norm = NormalizeVaultCleartextPath(vaultPath);
        foreach (var k in _syncedHashes.Keys)
            if (k == norm || k.StartsWith(norm + "/", StringComparison.Ordinal))
                _syncedHashes.TryRemove(k, out _);
    }

    /// <summary>A rename/move keeps the known content of the item (and of a folder's children).</summary>
    private void MoveSynced(string? from, string? to)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            ForgetSynced(from);
            ForgetSynced(to);
            return;
        }
        var f = NormalizeVaultCleartextPath(from);
        var t = NormalizeVaultCleartextPath(to);
        ForgetSynced(t);
        foreach (var kv in _syncedHashes.ToArray())
        {
            if (kv.Key != f && !kv.Key.StartsWith(f + "/", StringComparison.Ordinal)) continue;
            _syncedHashes.TryRemove(kv.Key, out _);
            _syncedHashes[t + kv.Key[f.Length..]] = kv.Value;
        }
    }

    private bool MatchesSynced(string vaultPath, byte[] clear) =>
        _syncedHashes.TryGetValue(NormalizeVaultCleartextPath(vaultPath), out var h) && h == Sha256Hex(clear);

    /// <summary>Drops cached listings of one vault directory so the next FETCH re-lists it.</summary>
    private void InvalidateListCache(string vaultDirPath)
    {
        var s = Session;
        if (s is null) return;
        var prefix = SessionScope(s) + NormalizeVaultCleartextPath(vaultDirPath) + "\0";
        foreach (var key in _placeholderListCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            _placeholderListCache.TryRemove(key, out _);
    }

    /// <summary>Names never uploaded: Office lock files, shell metadata, temp files apps rename into place.</summary>
    public static bool IsIgnoredLocalName(string name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void StartLocalChangeTracking()
    {
        StopLocalChangeTracking();
        try
        {
            var w = new FileSystemWatcher(SyncRootPath)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                               | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            w.Created += (_, e) => EnqueueLocal(e.FullPath);
            w.Changed += (_, e) => EnqueueLocal(e.FullPath);
            w.Renamed += (_, e) => EnqueueLocal(e.FullPath);
            w.Error += (_, _) => ScanForLocalItems();
            w.EnableRaisingEvents = true;
            _localWatcher = w;
        }
        catch (Exception ex)
        {
            Diag("local watcher failed: " + ex.Message);
        }
        var cts = new CancellationTokenSource();
        _localCts = cts;
        _localWorker = Task.Run(() => LocalWorkerAsync(cts.Token));
        // Items created while disconnected (locked) directly under the root.
        ScanForLocalItems();
    }

    private void StopLocalChangeTracking()
    {
        try { _localWatcher?.Dispose(); } catch { /* ignore */ }
        _localWatcher = null;
        try { _localCts?.Cancel(); } catch { /* ignore */ }
        try { _localWorker?.Wait(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }
        try { _localCts?.Dispose(); } catch { /* ignore */ }
        _localCts = null;
        _localWorker = null;
    }

    private void EnqueueLocal(string fullPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullPath) || IsSyncRootFsPath(fullPath)) return;
            if (IsIgnoredLocalName(Path.GetFileName(fullPath))) return;
            _localQueue[Path.GetFullPath(fullPath)] = DateTime.UtcNow;
            _localSignal.Release();
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// Queues non-placeholder entries under the root and inside non-placeholder folders. Never
    /// descends into placeholder folders (listing those would make the filter fetch from S3).
    /// </summary>
    private void ScanForLocalItems()
    {
        try
        {
            var stack = new Stack<string>();
            stack.Push(SyncRootPath);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    if (IsPlaceholder(entry) != false) continue;
                    EnqueueLocal(entry);
                    if (Directory.Exists(entry)) stack.Push(entry);
                }
            }
        }
        catch { /* best-effort */ }
    }

    private async Task LocalWorkerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _localSignal.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try { await ProcessLocalQueueAsync(force: false, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Diag("local worker: " + ex.Message); }
        }
    }

    /// <summary>
    /// Uploads every queued local item now, ignoring the quiet period (tests, lock flush).
    /// Returns how many items are still pending afterwards.
    /// </summary>
    public async Task<int> FlushLocalChangesAsync(CancellationToken ct = default)
    {
        for (var pass = 0; pass < 8 && !_localQueue.IsEmpty; pass++)
        {
            var before = _localQueue.Count;
            await ProcessLocalQueueAsync(force: true, ct).ConfigureAwait(false);
            if (_localQueue.Count >= before) break;
        }
        return _localQueue.Count;
    }

    private async Task ProcessLocalQueueAsync(bool force, CancellationToken ct)
    {
        if (_localQueue.IsEmpty || Session is null) return;
        await _localGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTime.UtcNow;
            // Parents before children so a folder is linked/created before its files.
            var ready = _localQueue
                .Where(kv => force || now - kv.Value >= QuietFor(kv.Key))
                .Select(kv => kv.Key)
                .OrderBy(p => p.Count(ch => ch == Path.DirectorySeparatorChar))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var path in ready)
            {
                ct.ThrowIfCancellationRequested();
                if (!_localQueue.TryGetValue(path, out var stamp)) continue;
                LocalResult result;
                try
                {
                    result = await ProcessLocalItemAsync(path, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Diag("local upload failed " + path + ": " + ex.GetType().Name + ": " + ex.Message);
                    result = LocalResult.Retry;
                }
                if (result == LocalResult.Done)
                {
                    // Keep the entry if a newer event arrived while we were uploading.
                    if (_localQueue.TryGetValue(path, out var latest) && latest == stamp)
                        _localQueue.TryRemove(path, out _);
                    _localFailures.TryRemove(path, out _);
                }
                else
                {
                    _localFailures.AddOrUpdate(path, 1, (_, n) => Math.Min(n + 1, 10));
                }
            }
        }
        finally
        {
            _localGate.Release();
        }
    }

    private TimeSpan QuietFor(string path)
    {
        var fails = _localFailures.TryGetValue(path, out var n) ? n : 0;
        return LocalChangeQuietPeriod + TimeSpan.FromSeconds(Math.Min(60, fails * fails));
    }

    private enum LocalResult { Done, Retry }

    private async Task<LocalResult> ProcessLocalItemAsync(string fsPath, CancellationToken ct)
    {
        var session = Session;
        if (session is null) return LocalResult.Retry;
        var isDir = Directory.Exists(fsPath);
        if (!isDir && !File.Exists(fsPath)) return LocalResult.Done; // gone (deleted / renamed away)
        if (IsIgnoredLocalName(Path.GetFileName(fsPath))) return LocalResult.Done;

        var vaultPath = TryMapFsPathToVaultCleartext(SyncRootPath, fsPath);
        if (vaultPath is null) return LocalResult.Done;

        var state = IsPlaceholder(fsPath);
        if (state is null) return LocalResult.Retry; // in use; try again later
        if (state == true) return LocalResult.Done;  // CfAPI callbacks own placeholders

        var parentFs = Path.GetDirectoryName(fsPath)!;
        if (!IsSyncRootFsPath(parentFs) && IsPlaceholder(parentFs) != true)
        {
            EnqueueLocal(parentFs); // parent is new too: it goes first
            return LocalResult.Retry;
        }

        var name = Path.GetFileName(fsPath);
        var parentVault = ParentVaultPath(vaultPath);
        var siblings = await session.ListNodesAsync(parentVault, ct).ConfigureAwait(false);
        var existing = siblings.FirstOrDefault(n => n.CleartextName == name);

        if (isDir)
        {
            if (existing is not null && existing.Kind != NodeKind.Directory)
                return RenameLocalToConflict(fsPath, name, siblings, session);

            var linked = existing is not null;
            if (!linked)
                await session.EnsureDirectoryPathAsync(vaultPath, ct).ConfigureAwait(false);
            InvalidateListCache(parentVault);
            if (!TryConvertToPlaceholder(fsPath, vaultPath, isDirectory: true))
                return LocalResult.Retry;
            Diag((linked ? "linked folder " : "created folder ") + vaultPath);
            if (linked)
            {
                // Show the vault's children next to the local ones.
                try { await RefreshDirectoryAsync(vaultPath, ct).ConfigureAwait(false); }
                catch (Exception ex) { Diag("refresh after link failed: " + ex.Message); }
            }
            foreach (var child in Directory.EnumerateFileSystemEntries(fsPath))
                if (IsPlaceholder(child) == false) EnqueueLocal(child);
            return LocalResult.Done;
        }

        byte[] clear;
        try
        {
            // FileShare.Read only: fails while a writer still has the file open.
            await using var fs = new FileStream(fsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            clear = new byte[fs.Length];
            var read = 0;
            while (read < clear.Length)
            {
                var n = await fs.ReadAsync(clear.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
            if (read != clear.Length) Array.Resize(ref clear, read);
        }
        catch (IOException)
        {
            return LocalResult.Retry;
        }
        catch (UnauthorizedAccessException)
        {
            return LocalResult.Retry;
        }

        Interlocked.Increment(ref _inFlightWriteBacks);
        try
        {
            if (existing is null)
            {
                var node = await session.PutAtCleartextPathAsync(vaultPath, clear, ct).ConfigureAwait(false);
                InvalidateListCache(parentVault);
                if (node.CleartextName != name)
                {
                    // Someone created the same name between our listing and the create-only put:
                    // the session kept theirs and saved ours as a conflict copy. Match it locally.
                    var moved = MoveLocal(fsPath, node.CleartextName);
                    if (moved is null) return LocalResult.Retry;
                    RememberSynced(ChildVaultPath(parentVault, node.CleartextName), clear);
                    TryConvertToPlaceholder(moved, ChildVaultPath(parentVault, node.CleartextName), isDirectory: false);
                    await TryRefreshAsync(parentVault, ct).ConfigureAwait(false);
                    return LocalResult.Done;
                }
                RememberSynced(vaultPath, clear);
                Diag("uploaded new file " + vaultPath);
                return TryConvertToPlaceholder(fsPath, vaultPath, isDirectory: false) ? LocalResult.Done : LocalResult.Retry;
            }

            if (existing.Kind == NodeKind.File)
            {
                var remote = await session.CatAsync(vaultPath, ct).ConfigureAwait(false);
                try
                {
                    if (CryptographicOperations.FixedTimeEquals(remote, clear))
                    {
                        RememberSynced(vaultPath, clear);
                        Diag("linked file " + vaultPath);
                        return TryConvertToPlaceholder(fsPath, vaultPath, isDirectory: false) ? LocalResult.Done : LocalResult.Retry;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(remote);
                }
            }

            // Different content (or a folder of that name) already in the vault: keep the vault's
            // copy, upload ours as a conflict copy, and make the local tree match.
            var taken = siblings.Select(s => s.CleartextName).ToHashSet(StringComparer.Ordinal);
            var stampTime = session.ConflictClock();
            var device = string.IsNullOrWhiteSpace(session.ConflictDeviceName) ? Environment.MachineName : session.ConflictDeviceName!;
            string conflictName;
            var attempt = 0;
            do { conflictName = VaultSession.ConflictCopyName(name, device, stampTime, attempt++); }
            while (taken.Contains(conflictName) || File.Exists(Path.Combine(parentFs, conflictName)) || Directory.Exists(Path.Combine(parentFs, conflictName)));
            var conflictVault = ChildVaultPath(parentVault, conflictName);
            var written = await session.PutAtCleartextPathAsync(conflictVault, clear, ct).ConfigureAwait(false);
            var finalVault = ChildVaultPath(parentVault, written.CleartextName);
            session.ConflictNotice?.Invoke($"\"{name}\" already exists in the vault; kept the vault copy and saved yours as \"{written.CleartextName}\".");
            var movedTo = MoveLocal(fsPath, written.CleartextName);
            if (movedTo is null) return LocalResult.Retry;
            RememberSynced(finalVault, clear);
            TryConvertToPlaceholder(movedTo, finalVault, isDirectory: false);
            InvalidateListCache(parentVault);
            await TryRefreshAsync(parentVault, ct).ConfigureAwait(false);
            Diag("conflict copy " + finalVault);
            return LocalResult.Done;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            Interlocked.Decrement(ref _inFlightWriteBacks);
        }
    }

    private LocalResult RenameLocalToConflict(string fsPath, string name, IReadOnlyList<VaultNode> siblings, VaultSession session)
    {
        var taken = siblings.Select(s => s.CleartextName).ToHashSet(StringComparer.Ordinal);
        var device = string.IsNullOrWhiteSpace(session.ConflictDeviceName) ? Environment.MachineName : session.ConflictDeviceName!;
        var now = session.ConflictClock();
        var parentFs = Path.GetDirectoryName(fsPath)!;
        string conflictName;
        var attempt = 0;
        do { conflictName = VaultSession.ConflictCopyName(name, device, now, attempt++); }
        while (taken.Contains(conflictName) || Directory.Exists(Path.Combine(parentFs, conflictName)) || File.Exists(Path.Combine(parentFs, conflictName)));
        var moved = MoveLocal(fsPath, conflictName);
        if (moved is null) return LocalResult.Retry;
        EnqueueLocal(moved);
        return LocalResult.Done;
    }

    private async Task TryRefreshAsync(string vaultDir, CancellationToken ct)
    {
        try { await RefreshDirectoryAsync(vaultDir, ct).ConfigureAwait(false); }
        catch (Exception ex) { Diag("refresh failed " + vaultDir + ": " + ex.Message); }
    }

    private static string? MoveLocal(string fsPath, string newName)
    {
        var dest = Path.Combine(Path.GetDirectoryName(fsPath)!, newName);
        try
        {
            if (Directory.Exists(fsPath)) Directory.Move(fsPath, dest);
            else File.Move(fsPath, dest);
            return dest;
        }
        catch (Exception ex)
        {
            Diag("local rename failed " + fsPath + ": " + ex.Message);
            return null;
        }
    }

    private static string ParentVaultPath(string vaultPath)
    {
        var norm = NormalizeVaultCleartextPath(vaultPath);
        var slash = norm.LastIndexOf('/');
        return slash <= 0 ? "/" : norm[..slash];
    }

    private static string ChildVaultPath(string parent, string name) =>
        parent == "/" ? "/" + name : parent.TrimEnd('/') + "/" + name;

    // ---- placeholder state / conversion ------------------------------------------------------

    private const uint FILE_READ_ATTRIBUTES = 0x0080;
    private const uint FILE_WRITE_ATTRIBUTES = 0x0100;
    private const uint FILE_WRITE_DATA = 0x0002;
    private const uint FILE_SHARE_ALL = 0x7;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFileNative(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    /// <summary>True for a cloud placeholder, false for a plain local item, null when it cannot be opened.</summary>
    public static bool? IsPlaceholder(string fsPath)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134)) return null;
        using var h = CreateFileNative(fsPath, FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid) return null;
        var buf = Marshal.AllocHGlobal(512);
        try
        {
            var hr = CfGetPlaceholderInfo(new HFILE(h.DangerousGetHandle()),
                CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_BASIC, buf, 512, out _);
            // ERROR_MORE_DATA still means "this is a placeholder".
            return hr.Succeeded || (int)hr == unchecked((int)0x800700EA);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>Converts a local file/folder into an in-sync placeholder whose identity is its vault path.</summary>
    public static bool TryConvertToPlaceholder(string fsPath, string vaultPath, bool isDirectory)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134)) return false;
        try
        {
            using var h = CreateFileNative(fsPath, FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | FILE_WRITE_DATA,
                FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (h.IsInvalid)
            {
                Diag("convert open failed " + fsPath + " err=" + Marshal.GetLastWin32Error());
                return false;
            }
            var identity = EncodeFileIdentity(vaultPath);
            var idPtr = Marshal.AllocHGlobal(identity.Length);
            try
            {
                Marshal.Copy(identity, 0, idPtr, identity.Length);
                var flags = CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC;
                if (isDirectory) flags |= CF_CONVERT_FLAGS.CF_CONVERT_FLAG_ENABLE_ON_DEMAND_POPULATION;
                var hr = CfConvertToPlaceholder(new HFILE(h.DangerousGetHandle()), idPtr, (uint)identity.Length,
                    flags, out _, IntPtr.Zero);
                if (hr.Failed)
                {
                    Diag("convert failed " + fsPath + " hr=0x" + ((int)hr).ToString("X8"));
                    return false;
                }
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(idPtr);
            }
        }
        catch (Exception ex)
        {
            Diag("convert threw " + fsPath + ": " + ex.Message);
            return false;
        }
    }
}
