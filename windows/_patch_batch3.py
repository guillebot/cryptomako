from pathlib import Path
import re

# Fix RefreshStatusStrip remote hint - always sync from VM
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml.cs")
t = p.read_text(encoding="utf-8")
old = '''        // Prefer Sync/remote error text; overlap banner is separate (always visible when set).
        if (!string.IsNullOrEmpty(_vm.RemoteChangeHint))
            BackupRemoteHintText.Text = _vm.RemoteChangeHint;
        LogBox.Text = _vm.Log;
        RefreshBackupSourcesListUi();
        RefreshBackupOverlapBanner();'''
new = '''        BackupRemoteHintText.Text = _vm.RemoteChangeHint;
        LogBox.Text = _vm.Log;
        RefreshBackupSourcesListUi();
        RefreshBackupOverlapBanner();'''
if old not in t:
    raise SystemExit("hint block missing: " + repr(t[t.find("BackupRemote"):t.find("BackupRemote")+200]))
t = t.replace(old, new, 1)
p.write_text(t, encoding="utf-8")
print("hint fix OK")

# ---- ShellSyncRoot: drop RecycleBinUri ----
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.CfApi\ShellSyncRoot.cs")
t = p.read_text(encoding="utf-8")
old = '''            HardlinkPolicy = Windows.Storage.Provider.StorageProviderHardlinkPolicy.None,
            ProviderId = CloudFilesProvider.ProviderId,
            RecycleBinUri = new Uri("https://cryptomako.local/recycle"),
            Context = Windows.Security.Cryptography.CryptographicBuffer.ConvertStringToBinary(
                syncRootId, Windows.Security.Cryptography.BinaryStringEncoding.Utf8),'''
new = '''            HardlinkPolicy = Windows.Storage.Provider.StorageProviderHardlinkPolicy.None,
            ProviderId = CloudFilesProvider.ProviderId,
            // Do NOT set RecycleBinUri. A fake https://cryptomako.local/recycle caused Explorer
            // context-menu / shell verbs to block on DNS (~2–7s+). Omit until a real recycle UX exists.
            Context = Windows.Security.Cryptography.CryptographicBuffer.ConvertStringToBinary(
                syncRootId, Windows.Security.Cryptography.BinaryStringEncoding.Utf8),'''
if old not in t:
    raise SystemExit("RecycleBinUri block missing")
t = t.replace(old, new, 1)
p.write_text(t, encoding="utf-8")
print("ShellSyncRoot OK")

# ---- CloudFilesProvider: FETCH_PLACEHOLDERS fast-path when already populated ----
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.CfApi\CloudFilesProvider.cs")
t = p.read_text(encoding="utf-8")

old = '''    private static void OnFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var provider = FromContext(info);
        var pattern = parameters.FetchPlaceholders.Pattern;
        // Sync-root FileIdentity is often the provider Context / SyncRootId ("CryptoMako!SID!account"),
        // not a vault path. ResolveVaultPathFromCallback must reject that or we would seed wrongly.
        var dirPath = provider?.ResolveVaultPathFromCallback(info) ?? "/";

        try
        {
            if (provider?.Session is not null
                && provider.GetStatus().Registered
                && TryListImmediatePlaceholders(provider.Session, dirPath, out var children, pattern)
                && children.Count > 0)
            {
                try { _ = provider.CreatePlaceholders(children); }
                catch
                {
                    // Soft: ACK still succeeds so Explorer retries; ACCESS_DENIED poisons the dir.
                }
            }
        }
        catch
        {
            /* soft ? still ACK empty keep-on-demand below */
        }

        TransferPlaceholders(
            info,
            Array.Empty<CloudFilesPlaceholder>(),
            success: true,
            disableOnDemand: false);
    }'''

# The catch comment may have encoding issues - use regex
m = re.search(
    r"    private static void OnFetchPlaceholders\(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters\)\r?\n    \{.*?\r?\n    \}",
    t, re.S)
if not m:
    raise SystemExit("OnFetchPlaceholders not found")
print("found OnFetchPlaceholders len", len(m.group(0)))

new = r'''    private static void OnFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var provider = FromContext(info);
        var pattern = parameters.FetchPlaceholders.Pattern;
        // Sync-root FileIdentity is often the provider Context / SyncRootId ("CryptoMako!SID!account"),
        // not a vault path. ResolveVaultPathFromCallback must reject that or we would seed wrongly.
        var dirPath = provider?.ResolveVaultPathFromCallback(info) ?? "/";

        // Fast path: when the directory already has children on disk, ACK immediately without an
        // S3 ListNodes round-trip. Explorer right-click / property / verb queries re-enter FETCH
        // and used to block the shell for seconds waiting on network I/O before TRANSFER ACK.
        var alreadyPopulated = provider is not null && DirectoryHasLocalChildren(provider, dirPath);

        try
        {
            if (!alreadyPopulated
                && provider?.Session is not null
                && provider.GetStatus().Registered
                && TryListImmediatePlaceholders(provider.Session, dirPath, out var children, pattern)
                && children.Count > 0)
            {
                try { _ = provider.CreatePlaceholders(children); }
                catch
                {
                    // Soft: ACK still succeeds so Explorer retries; ACCESS_DENIED poisons the dir.
                }
            }
        }
        catch
        {
            /* soft — still ACK empty keep-on-demand below */
        }

        TransferPlaceholders(
            info,
            Array.Empty<CloudFilesPlaceholder>(),
            success: true,
            disableOnDemand: false);
    }

    /// <summary>
    /// True when the sync-root directory for <paramref name="vaultDirPath"/> already has any
    /// filesystem entries (placeholders or hydrated). Used to skip S3 on re-FETCH.
    /// </summary>
    private static bool DirectoryHasLocalChildren(CloudFilesProvider provider, string vaultDirPath)
    {
        try
        {
            var fs = TryMapVaultCleartextToFsPath(provider.SyncRootPath, vaultDirPath);
            if (fs is null || !Directory.Exists(fs))
                return false;
            using var e = Directory.EnumerateFileSystemEntries(fs).GetEnumerator();
            return e.MoveNext();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Maps vault cleartext ("/" or "/Backups/MONSTER") to an absolute sync-root path.</summary>
    public static string? TryMapVaultCleartextToFsPath(string syncRootPath, string? vaultCleartextPath)
    {
        if (string.IsNullOrWhiteSpace(syncRootPath))
            return null;
        var root = Path.GetFullPath(syncRootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(vaultCleartextPath) || vaultCleartextPath == "/")
            return root;
        var rel = vaultCleartextPath.Replace('\\', '/').Trim().TrimStart('/');
        if (string.IsNullOrEmpty(rel) || rel.Contains("..", StringComparison.Ordinal))
            return null;
        return Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
    }'''

t = t[:m.start()] + new + t[m.end():]
p.write_text(t, encoding="utf-8")
print("CloudFilesProvider OK")
