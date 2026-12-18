using System.Diagnostics;
using System.Runtime.InteropServices;
using CryptoMako.App;
using CryptoMako.CfApi;
using CryptoMako.Vault;

namespace CryptoMako.Desktop;

/// <summary>
/// Owns the soft CfAPI <see cref="CloudFilesProvider"/> lifetime for the WinUI host.
/// On successful Connect, binds the provider to <see cref="MainViewModel.ExplorerViewer"/>
/// so Lock High can Disconnect it. Unregister is explicit / process exit — not Lock.
/// Soft Connect failures must not clear vault-unlocked state (macOS soft Finder semantics).
/// </summary>
internal sealed class ExplorerViewerController : IDisposable
{
    /// <summary>HRESULT 0x8007016A — ERROR_CLOUD_FILE_ACCESS_DENIED / "The cloud operation is invalid".</summary>
    private const int CloudOperationInvalidHResult = unchecked((int)0x8007016A);

    private readonly Logger _vm;
    private readonly VaultController _vault;
    private readonly string _syncRootPath;
    private readonly string _account;
    private CloudFilesProvider? _provider;
    private bool _disposed;

    /// <summary>
    /// Serializes CfAPI connect / unregister / delete for this vault now that they run on the thread pool
    /// instead of the UI thread (a lock scrub must not race the connect that follows an unlock).
    /// </summary>
    private readonly SemaphoreSlim _shellGate = new(1, 1);

    /// <summary>Log sink that prefixes the vault name (several vaults connect side by side).</summary>
    private sealed class Logger(MainViewModel vm, VaultController vault)
    {
        public void LogLine(string line) => vm.LogLine(vault.Profile is null ? line : $"[{vault.Name}] {line}");
    }

    public ExplorerViewerController(MainViewModel vm, VaultController vault)
    {
        _vm = new Logger(vm, vault);
        _vault = vault;
        _syncRootPath = AppPaths.SyncRootPathFor(vault.Profile);
        _account = vault.SyncRootAccount;
    }

    public VaultController Vault => _vault;

    public bool IsConnected => _provider?.IsConnected == true;

    public string SyncRootPath => _syncRootPath;

    /// <summary>Uploads not yet in the vault (in-flight + failed write-backs still on disk).</summary>
    public int PendingUploads => _provider?.PendingUploads ?? 0;

    /// <summary>Write-backs in flight (excluding failed ones waiting for a retry).</summary>
    public int InFlightOnly() => _provider?.InFlightWriteBacks ?? 0;

    /// <summary>Retry failed uploads while the vault is still unlocked.</summary>
    public int RetryDirtyUploads() => _provider?.RetryDirtyUploads() ?? 0;

    /// <summary>Anything of this vault left on disk (sync root contents or earlier copies).</summary>
    public bool HasLocalCopy => SyncRootRemoval.HasLocalCopy(_syncRootPath);

    private CloudFilesProvider NewProvider() => new(_syncRootPath) { DisplayName = _vault.ExplorerDisplayName };

    /// <summary>
    /// Scrub orphans → fresh root dir → Register → CfConnect (keep alive) → soft populate →
    /// probe list. Opens Explorer ONLY when connected AND probe succeeds (never on 0x8007016A).
    /// </summary>
    /// <summary>
    /// Runs the whole connect on the thread pool. Its synchronous prefix (orphan scrub via WinRT
    /// Unregister, then the sync-root recreate/delete) walks every placeholder under the sync root;
    /// with a large mirrored tree (hundreds of thousands of backup files) that takes many minutes and,
    /// started on the WinUI dispatcher after unlock, froze the window at launch ("Not Responding", one
    /// core at 100 %).
    /// </summary>
    public Task ConnectAsync(CancellationToken ct = default) =>
        ShellWork.RunOffCallerAsync(() => ConnectSerializedAsync(ct));

    private async Task ConnectSerializedAsync(CancellationToken ct)
    {
        if (!await _shellGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _vm.LogLine("CfAPI connect waiting: earlier Explorer work for this vault (lock removal / unregister) is still finishing");
            await _shellGate.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            await ConnectCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _shellGate.Release();
        }
    }

    private async Task ConnectCoreAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_vault.Session is null)
            throw new InvalidOperationException("unlock vault before connecting Explorer viewer");

        _provider ??= NewProvider();

        if (!_provider.IsWindowsCloudFilesAvailable)
            throw new PlatformNotSupportedException("CfAPI Explorer viewer requires Windows 10 1803+.");

        var registeredThisCall = false;
        try
        {
            // Fast path: the sync root is still registered at this folder (previous session quit or
            // crashed while unlocked, or the vault is kept on this PC when locked). Adopt it and
            // reconnect instead of unregistering and deleting hundreds of thousands of placeholders.
            if (TryReuseExistingSyncRoot())
            {
                registeredThisCall = true;
                try
                {
                    await FinishConnectAsync(ct, reused: true).ConfigureAwait(false);
                    return;
                }
                catch (Exception rex) when (rex is not OperationCanceledException)
                {
                    _vm.LogLine("CfAPI: reused sync root did not come up cleanly, doing a full recreate: " + ShortEx(rex));
                    try { _provider?.Disconnect(); } catch { /* ignore */ }
                    _vault.BindExplorerViewer(null);
                }
            }

            // Always start clean: disconnect + scrub ALL CryptoMako orphans, then fresh root dir.
            // Never leave a registered-but-disconnected root for Explorer to open.
            _provider ??= NewProvider();
            try { _provider.Disconnect(); } catch { /* ignore */ }
            var scrub = _provider.CleanupOrphans(_account);
            _vm.LogLine("CfAPI orphan cleanup: " + scrub.Replace('\n', ' '));
            try { _provider.Dispose(); } catch { /* ignore */ }
            // ALWAYS hard-recreate the sync-root directory. Leftover reparse/placeholder
            // state from a prior Register is a common source of live 0x8007016A even after CfConnect.
            HardRecreateSyncRootDirectory();
            _provider = NewProvider();

            // AttachSession BEFORE Register/Connect. WinRT Register creates a NameSpace pin and
            // Explorer may FETCH_PLACEHOLDERS immediately; a null Session fail-closes with
            // ACCESS_DENIED and poisons the root (Location is not available / cloud invalid)
            // for the rest of the process lifetime.
            _provider.AttachSession(_vault.Session);

            // Register then CfConnect with no await in between (minimize shell race).
            EnsureRegistered(_account);
            registeredThisCall = true;

            await FinishConnectAsync(ct, reused: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _vm.LogLine("CfAPI connect failed: " + ex.Message.Replace('\n', ' '));
            try { _provider?.Disconnect(); } catch { /* ignore */ }
            _vault.BindExplorerViewer(null);
            // Always scrub after a failed Register/Connect so Explorer never keeps a dead pin.
            if (registeredThisCall && _provider is not null)
            {
                try
                {
                    var scrub = _provider.CleanupOrphans(_account);
                    _vm.LogLine("CfAPI hard-fail cleanup: " + scrub.Replace('\n', ' '));
                }
                catch { /* ignore */ }
            }
            throw;
        }
    }

    /// <summary>
    /// Adopts this vault's existing shell registration when the folder exists and is registered there.
    /// Cheap (registry reads only): never unregisters or deletes anything.
    /// </summary>
    private bool TryReuseExistingSyncRoot()
    {
        try
        {
            _provider ??= NewProvider();
            if (!Directory.Exists(_syncRootPath)) return false;
            if (_vault.Session is null) return false;
            _provider.AttachSession(_vault.Session);
            if (!_provider.TryAdoptExistingRegistration(_account)) return false;
            try
            {
                var n32 = _provider.RemoveStale32BitNamespaceEntries();
                if (n32 > 0) _vm.LogLine("CfAPI: removed stale 32-bit Explorer entries: " + n32);
            }
            catch { /* ignore */ }
            _vm.LogLine("CfAPI: reusing existing sync root registration at " + _syncRootPath + " (no unregister / delete)");
            return true;
        }
        catch (Exception ex)
        {
            _vm.LogLine("CfAPI: reuse check failed: " + ShortEx(ex));
            return false;
        }
    }

    /// <summary>Connect, seed root placeholders, probe, and open Explorer. Shared by reuse and fresh paths.</summary>
    private async Task FinishConnectAsync(CancellationToken ct, bool reused)
    {
        if (_provider is null)
            throw new InvalidOperationException("provider missing");
            _provider.Connect();
            if (!_provider.IsConnected)
                throw new InvalidOperationException("CfConnectSyncRoot did not leave the provider connected");

            _vault.BindExplorerViewer(_provider);

            try
            {
                 // Root level only — nested dirs seed on FETCH_PLACEHOLDERS (avoids full-tree S3 walk + serial CfCreate).
                var n = await _provider.PopulateRootPlaceholdersAsync(recursive: false, ct: ct)
                    .ConfigureAwait(false);
                _vm.LogLine($"CfAPI placeholders seeded (root-only): {n} under {_syncRootPath}");
                // Re-enable on-demand population on the root so Explorer FETCH_PLACEHOLDERS
                // still fires after soft seed (and recovers if a prior empty TRANSFER disabled it).
                // Do NOT CfUpdatePlaceholder the sync root (0x8007016A / "cloud operation is invalid").
                if (n == 0)
                {
                    try
                    {
                        var refreshed = await _provider.RefreshDirectoryAsync("/", ct).ConfigureAwait(false);
                        _vm.LogLine($"CfAPI root refresh placeholders: {refreshed}");
                    }
                    catch (Exception rex)
                    {
                        _vm.LogLine("CfAPI root refresh (soft): " + rex.Message.Replace("\n", " "));
                    }
                }
            }
            catch (Exception ex)
            {
                // Soft: stay connected so Explorer can enumerate / FETCH_PLACEHOLDERS on demand.
                _vm.LogLine("CfAPI populate (soft): " + ex.Message.Replace("\n", " "));
            }

            var probe = ProbeSyncRootListing();
            _vm.LogLine(probe);
            var xprobe = await ProbeCrossProcessListingWithRetryAsync(ct).ConfigureAwait(false);
            _vm.LogLine(xprobe);

            if (!_provider.IsConnected
                || !probe.StartsWith("CfAPI sync root OK", StringComparison.Ordinal)
                || !xprobe.StartsWith("CfAPI sync root OK", StringComparison.Ordinal))
            {
                // In-proc OK but cross-process FAIL is the Desktop?Explorer failure mode.
                // Scrub so Explorer never keeps a dead pin.
                _vm.LogLine("CfAPI: sync root not listable after Connect ? scrubbing registration (avoid dead pin)");
                try { _provider.Disconnect(); } catch { /* ignore */ }
                _vault.BindExplorerViewer(null);
                try
                {
                    var scrubFail = _provider.CleanupOrphans(_account);
                    _vm.LogLine("CfAPI unlistable cleanup: " + scrubFail.Replace('\n', ' '));
                }
                catch { /* ignore */ }
                throw new InvalidOperationException(
                    "CfAPI sync root not listable after Connect: inproc=[" + probe + "] xproc=[" + xprobe + "]");
            }

            // Re-probe after a short settle ? never open Explorer on a still-invalid root.
            await Task.Delay(500, ct).ConfigureAwait(false);
            var probe2 = ProbeSyncRootListing();
            var xprobe2 = await ProbeCrossProcessListingWithRetryAsync(ct).ConfigureAwait(false);
            _vm.LogLine("CfAPI re-probe before Explorer open: " + probe2);
            _vm.LogLine("CfAPI re-probe cross-process: " + xprobe2);
            if (probe2.StartsWith("CfAPI sync root OK", StringComparison.Ordinal)
                && xprobe2.StartsWith("CfAPI sync root OK", StringComparison.Ordinal))
                TryOpenSyncRootInExplorer(requireLiveProbe: true);
            else
            {
                _vm.LogLine("CfAPI: re-probe failed ? scrubbing (avoid OS cloud dialog)");
                try { _provider.Disconnect(); } catch { /* ignore */ }
                _vault.BindExplorerViewer(null);
                try { _provider.CleanupOrphans(_account); } catch { /* ignore */ }
                throw new InvalidOperationException(
                    "CfAPI sync root re-probe failed: inproc=[" + probe2 + "] xproc=[" + xprobe2 + "]");
            }

            var st = _provider.GetStatus();
            _vm.LogLine(
                "CfAPI Explorer connected — registered=" + st.Registered +
                " connected=" + st.Connected +
                " winrt=" + st.WinRtShell +
                " shell=" + (st.ShellRegistration ?? "?") +
                " path=" + _syncRootPath +
                " reused=" + reused);
    }

    /// <summary>
    /// After unregister, a former placeholder root can still throw 0x8007016A on enum.
    /// Recreate a plain directory so Register/Connect start clean.
    /// </summary>
    /// <summary>
    /// Always move aside any existing SyncRoot and create a plain new directory.
    /// Conditional recreate was insufficient: a live WinRT root can still ENUM-fail with
    /// 0x8007016A while Desktop holds CfConnect if the folder carries poisoned placeholder state.
    /// </summary>
    private void HardRecreateSyncRootDirectory()
    {
        var path = _syncRootPath;
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        try
        {
            if ((Directory.Exists(path) || File.Exists(path)) && _vault.RemoveWhenLocked)
            {
                // "Remove from this PC when locked": never keep an old cleartext copy aside.
                // Rename aside (instant) and delete in the background instead of walking every placeholder here.
                var aside = Directory.Exists(path) ? SyncRootRemoval.MoveAsideForRemoval(path) : null;
                if (aside is not null)
                    _ = SyncRootRemoval.DeleteInBackgroundAsync(new[] { aside });
                else if (!SyncRootRemoval.DeleteTree(path))
                    _vm.LogLine("CfAPI: old SyncRoot could not be fully deleted (retried at launch)");
            }
            if (Directory.Exists(path) || File.Exists(path))
            {
                var bak = path + "-dead-" + DateTime.UtcNow.ToString("HHmmssfff");
                try { Directory.Move(path, bak); }
                catch
                {
                    try { Directory.Delete(path, recursive: true); }
                    catch (Exception ex)
                    {
                        _vm.LogLine("CfAPI: SyncRoot hard-delete: " + ShortEx(ex));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _vm.LogLine("CfAPI: SyncRoot hard-recreate move: " + ShortEx(ex));
        }

        Directory.CreateDirectory(path);
        // Verify plain (no cloud invalid) before Register.
        try
        {
            _ = Directory.EnumerateFileSystemEntries(path).Take(1).ToList();
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("SyncRoot still has ReparsePoint after recreate");
            _vm.LogLine("CfAPI: SyncRoot hard-recreated (plain) at " + path);
        }
        catch (Exception ex)
        {
            _vm.LogLine("CfAPI: SyncRoot plain-check failed: " + ShortEx(ex));
            throw;
        }
    }

    /// <summary>Alias used by register-retry path — always hard-recreate.</summary>
    private void EnsureFreshSyncRootDirectory() => HardRecreateSyncRootDirectory();

    /// <summary>
    /// Directory listing probe — surfaces "cloud operation is invalid" (0x8007016A) in the UI log
    /// when the sync root is registered without a live CfConnect.
    /// </summary>
    private string ProbeSyncRootListing()
    {
        try
        {
            var entries = Directory.EnumerateFileSystemEntries(_syncRootPath).Take(20).ToList();
            // Empty can be a legit empty vault, but with a live provider it must still ENUM
            // without 0x8007016A. Callers gate Explorer open on the OK prefix.
            return "CfAPI sync root OK — " + entries.Count + " entries under " + _syncRootPath
                + (entries.Count == 0 ? " (empty)" : " sample=[" + string.Join(", ", entries.Select(Path.GetFileName).Take(5)) + "]");
        }
        catch (Exception ex)
        {
            if (IsCloudInvalid(ex))
                return "CfAPI sync root LIST FAIL (0x8007016A cloud invalid): " + ShortEx(ex);
            return "CfAPI sync root LIST FAIL: " + ShortEx(ex);
        }
    }

    /// <summary>
    /// Out-of-process directory enum ? the real Explorer/cmd path. In-process enum can succeed
    /// while other processes still get 0x8007016A if SyncRoot FETCH TRANSFER poisons the root.
    /// </summary>
    private async Task<string> ProbeCrossProcessListingWithRetryAsync(CancellationToken ct)
    {
        string last = ProbeCrossProcessListing();
        if (last.StartsWith("CfAPI sync root OK", StringComparison.Ordinal))
            return last;
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(400, ct).ConfigureAwait(false);
            last = ProbeCrossProcessListing();
            if (last.StartsWith("CfAPI sync root OK", StringComparison.Ordinal))
                return last;
        }
        return last;
    }

    private string ProbeCrossProcessListing()
    {
        var path = _syncRootPath;
        try
        {
            // This probe must list from ANOTHER process: CfAPI treats the provider's own
            // process differently, and the in-process probe already covers that side.
            // The path never goes into the command line: cmd reads it from an env var.
            // The expansion is quoted, so & | < > ^ stay literal; a "%" in the value is
            // not expanded again; delayed expansion is off; Windows paths cannot
            // contain the quote character.
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = "/d /v:off /c dir /b \"%CRYPTOMAKO_PROBE_PATH%\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.Environment["CRYPTOMAKO_PROBE_PATH"] = path;
            using var proc = Process.Start(psi);
            if (proc is null)
                return "CfAPI sync root LIST FAIL (cross-process): failed to start cmd";
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(15000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return "CfAPI sync root LIST FAIL (cross-process): cmd timeout";
            }
            var err = (stderr ?? "").Trim();
            var outTrim = (stdout ?? "").Trim();
            if (proc.ExitCode == 0)
            {
                var names = outTrim.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                return "CfAPI sync root OK (cross-process) ? " + names.Length
                    + " sample=[" + string.Join(", ", names.Take(5)) + "]";
            }
            var combined = (outTrim + " " + err).Trim();
            if (combined.Contains("cloud operation is invalid", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("0x8007016A", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("File Not Found", StringComparison.OrdinalIgnoreCase))
                return "CfAPI sync root LIST FAIL (cross-process 0x8007016A): " + combined;
            return "CfAPI sync root LIST FAIL (cross-process): exit=" + proc.ExitCode + " " + combined;
        }
        catch (Exception ex)
        {
            if (IsCloudInvalid(ex))
                return "CfAPI sync root LIST FAIL (cross-process 0x8007016A): " + ShortEx(ex);
            return "CfAPI sync root LIST FAIL (cross-process): " + ShortEx(ex);
        }
    }


    private void EnsureRegistered(string account)
    {
        if (_provider is null) return;
        if (_provider.GetStatus().Registered) return;
        try
        {
            _provider.RegisterSyncRoot(account);
            var st = _provider.GetStatus();
            _vm.LogLine(
                "CfAPI registered shell=" + (st.ShellRegistration ?? "?") +
                " winrt=" + st.WinRtShell +
                " id=" + (st.ShellSyncRootId ?? "?"));
        }
        catch (Exception first)
        {
            // Orphan / stale registration: tear down, refresh dir, retry once.
            _vm.LogLine("CfAPI register retry after: " + ShortEx(first));
            try { _provider.CleanupOrphans(account); } catch { /* ignore */ }
            try { _provider.Dispose(); } catch { /* ignore */ }
            EnsureFreshSyncRootDirectory();
            _provider = NewProvider();
            _provider.RegisterSyncRoot(account);
            var st = _provider.GetStatus();
            _vm.LogLine(
                "CfAPI registered (retry) shell=" + (st.ShellRegistration ?? "?") +
                " winrt=" + st.WinRtShell +
                " id=" + (st.ShellSyncRootId ?? "?"));
        }
    }

    /// <summary>
    /// Open File Explorer at the sync root only when CfConnect is live and a probe list works.
    /// Never opens on 0x8007016A — that would surface the OS "Location is not available" dialog.
    /// </summary>
    public void TryOpenSyncRootInExplorer(bool requireLiveProbe = true)
    {
        if (_provider is null || !_provider.IsConnected)
        {
            _vm.LogLine("CfAPI: skip Explorer open — viewer not connected");
            return;
        }

        if (requireLiveProbe)
        {
            var probe = ProbeSyncRootListing();
            var xprobe = ProbeCrossProcessListing();
            if (!probe.StartsWith("CfAPI sync root OK", StringComparison.Ordinal)
                || !xprobe.StartsWith("CfAPI sync root OK", StringComparison.Ordinal))
            {
                _vm.LogLine("CfAPI: skip Explorer open ? inproc=[" + probe + "] xproc=[" + xprobe + "]");
                return;
            }
        }

        try
        {
            Directory.CreateDirectory(_syncRootPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + _syncRootPath + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _vm.LogLine("open Explorer: " + ShortEx(ex));
        }
    }

    /// <summary>
    /// "Remove from this PC when locked": disconnect (so deletes never reach the vault), keep files whose
    /// upload never finished in Documents\CryptoMako unsynced, unregister only this vault's sync root,
    /// delete its local tree and earlier copies, and drop its in-memory caches. Returns the preserved folder.
    /// </summary>
    /// <summary>Same removal on the thread pool (unregister + deleting the local tree can take minutes).</summary>
    public Task<string?> RemoveLocationAsync(VaultSession? lockedSession) =>
        ShellWork.RunOffCallerAsync(() => RemoveLocation(lockedSession));

    public string? RemoveLocation(VaultSession? lockedSession)
    {
        _shellGate.Wait();
        try { return RemoveLocationCore(lockedSession); }
        finally { _shellGate.Release(); }
    }

    private string? RemoveLocationCore(VaultSession? lockedSession)
    {
        // The vault was unlocked again while this removal waited (behind an earlier removal, or while
        // the user unlocked right after Lock): never delete the location of an unlocked vault, and never
        // keep the shell gate busy so the connect that follows the unlock can run.
        if (_vault.IsUnlocked)
        {
            _vm.LogLine("CfAPI: skipped removing from this PC - the vault is unlocked again");
            return null;
        }
        var provider = _provider;
        string? preserved = null;
        try { provider?.Disconnect(); } catch { /* ignore */ }
        // Move the local tree aside first: a directory rename is instant even for a mirrored backup of
        // hundreds of thousands of placeholders. Deleting in place (Unregister walking the folder, then
        // DeleteTree) held the per-vault shell gate for many minutes, so Unlock never connected Explorer
        // and Connect Explorer clicks queued behind it with no result.
        var aside = SyncRootRemoval.MoveAsideForRemoval(_syncRootPath);
        if (provider is not null)
        {
            var source = aside ?? _syncRootPath;
            try
            {
                preserved = SyncRootRemoval.PreserveFiles(source, provider.DirtyFiles.Select(f => RemapAside(f, aside)), AppPaths.UnsyncedFilesDir,
                    _vault.Name, DateTimeOffset.Now);
            }
            catch
            {
                // Could not keep the unsynced files: put the tree back so nothing is lost, and fail as before.
                if (aside is not null && !Directory.Exists(_syncRootPath))
                    try { Directory.Move(aside, _syncRootPath); } catch { /* stays aside; launch cleanup keeps it */ }
                throw;
            }
            provider.ForgetDirtyFiles();
            try { provider.ClearCaches(lockedSession); } catch { /* ignore */ }
            try { provider.UnregisterSyncRoot(_account); } catch (Exception ex) { _vm.LogLine("CfAPI unregister: " + ShortEx(ex)); }
            try { provider.CleanupOrphans(_account); } catch { /* ignore */ }
            try { provider.Dispose(); } catch { /* ignore */ }
            _provider = null;
        }
        else
        {
            // Not connected this session (e.g. launch cleanup): scrub this account's registration only.
            try
            {
                using var p = NewProvider();
                p.CleanupOrphans(_account);
            }
            catch { /* non-Windows / already clean */ }
        }
        bool ok;
        if (aside is not null)
        {
            // Already gone from the sync-root path; delete the moved tree and older leftovers in the background.
            ok = !Directory.Exists(_syncRootPath);
            var toDelete = new List<string> { aside };
            toDelete.AddRange(SyncRootRemoval.LeftoverDirs(_syncRootPath).Where(d => !string.Equals(d, aside, StringComparison.OrdinalIgnoreCase)));
            _ = SyncRootRemoval.DeleteInBackgroundAsync(toDelete);
        }
        else
        {
            ok = SyncRootRemoval.DeleteTree(_syncRootPath);
            foreach (var old in SyncRootRemoval.LeftoverDirs(_syncRootPath))
                ok &= SyncRootRemoval.DeleteTree(old);
        }
        if (!ok)
            throw new IOException("Some local files of this vault could not be deleted (in use?). They are retried at the next launch.");
        _vm.LogLine("removed from this PC: " + _syncRootPath + (aside is null ? "" : " (moved aside, deleting in background)") + (preserved is null ? "" : "; unsynced files kept in " + preserved));
        return preserved;
    }

    /// <summary>Dirty-file path after the sync root was moved aside (same relative path under the moved folder).</summary>
    private string RemapAside(string file, string? aside)
    {
        if (aside is null) return file;
        var root = Path.GetFullPath(_syncRootPath).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(file);
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? aside + full[root.Length..]
            : file;
    }

    /// <summary>Disconnect + clear VM binding. Leaves sync root registered.</summary>
    public void Disconnect()
    {
        _shellGate.Wait();
        try { DisconnectCore(); }
        finally { _shellGate.Release(); }
    }

    private void DisconnectCore()
    {
        if (_vault.ExplorerViewer is not null)
            _vault.DisconnectExplorerViewer();
        else if (_provider is not null && _provider.IsConnected)
        {
            try { _provider.Disconnect(); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Same as <see cref="Disconnect"/>, but CfDisconnectSyncRoot runs on the thread pool with a timeout,
    /// so a stalled CfAPI callback never freezes the WinUI thread. Serialized with connect / unregister
    /// by the per-vault shell gate.
    /// </summary>
    public async Task<ExplorerDisconnectResult> DisconnectAsync(TimeSpan? timeout = null)
    {
        if (_vault.ExplorerViewer is null && (_provider is null || !_provider.IsConnected))
            return ExplorerDisconnectResult.NotConnected;
        return await ExplorerDisconnect.RunAsync(Disconnect, timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Off-UI-thread <see cref="Shutdown"/>: disconnect + unregister + dispose on the thread pool, bounded by
    /// the timeout (a stalled CfDisconnectSyncRoot keeps finishing in the background). Serialized with
    /// connect / unregister by the per-vault shell gate.
    /// </summary>
    public Task<ExplorerDisconnectResult> ShutdownAsync(TimeSpan? timeout = null) =>
        ExplorerDisconnect.RunAsync(Shutdown, timeout);

    /// <summary>Disconnect, unregister, dispose provider (process exit / explicit tear-down).</summary>
    public void Shutdown()
    {
        _shellGate.Wait();
        try { ShutdownCore(); }
        finally { _shellGate.Release(); }
    }

    private void ShutdownCore()
    {
        DisconnectCore();
        if (_provider is null) return;
        try { _provider.CleanupOrphans(_account); } catch { /* ignore */ }
        try { _provider.Dispose(); } catch { /* ignore */ }
        _provider = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shutdown();
    }

    private static bool IsCloudInvalid(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is IOException io && io.HResult == CloudOperationInvalidHResult)
                return true;
            if (e is COMException com && com.HResult == CloudOperationInvalidHResult)
                return true;
            var msg = e.Message ?? "";
            if (msg.Contains("cloud operation is invalid", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("0x8007016A", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("8007016A", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string ShortEx(Exception ex) =>
        ex.Message.Replace('\n', ' ').Replace('\r', ' ');
}
