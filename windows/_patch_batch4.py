from pathlib import Path
import re

p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.App\MainViewModel.cs")
t = p.read_text(encoding="utf-8")
needle = '        if (_session is null)\n            throw new InvalidOperationException("unlock vault first");\n\n        var sources = BackupSources.Sources.ToList();'
# normalize CRLF
t_norm = t.replace("\r\n", "\n")
needle_n = needle
if needle_n not in t_norm:
    raise SystemExit("SyncAsync head missing")
insert = '''        if (_session is null)
            throw new InvalidOperationException("unlock vault first");

        // Re-read backup-sources.json every Sync Now so adds/removes after Unlock are never stale.
        if (File.Exists(AppPaths.BackupSourcesPath))
        {
            BackupSources = BackupSourcesStore.LoadFromFile(AppPaths.BackupSourcesPath);
            RefreshBackupSourcesSummary();
            OnPropertyChanged(nameof(BackupSources));
        }

        var sources = BackupSources.Sources.ToList();'''
t_norm = t_norm.replace(needle_n, insert, 1)
p.write_text(t_norm.replace("\n", "\r\n"), encoding="utf-8")
print("Sync reload OK")

p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.CfApi\CloudFilesProvider.cs")
t = p.read_text(encoding="utf-8").replace("\r\n", "\n")
if "_placeholderListCache" not in t:
    old = "    private CF_CALLBACK_REGISTRATION[]? _callbackTable;"
    new = old + '''
    // Short-lived ListNodes cache so concurrent/rapid FETCH_PLACEHOLDERS do not stampede S3.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Utc, IReadOnlyList<CloudFilesPlaceholder> Items)> _placeholderListCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan PlaceholderListCacheTtl = TimeSpan.FromSeconds(5);'''
    if old not in t:
        raise SystemExit("callback table field missing")
    t = t.replace(old, new, 1)

m = re.search(
    r"    public static bool TryListImmediatePlaceholders\(\n        VaultSession\? session,\n        string\? directoryCleartextPath,\n        out IReadOnlyList<CloudFilesPlaceholder> placeholders,\n        string\? pattern = null\)\n    \{.*?\n    \}",
    t, re.S)
if not m:
    raise SystemExit("TryListImmediatePlaceholders not found")
new = '''    public static bool TryListImmediatePlaceholders(
        VaultSession? session,
        string? directoryCleartextPath,
        out IReadOnlyList<CloudFilesPlaceholder> placeholders,
        string? pattern = null)
    {
        placeholders = Array.Empty<CloudFilesPlaceholder>();
        if (session is null || string.IsNullOrWhiteSpace(directoryCleartextPath))
            return false;
        try
        {
            var parent = NormalizeVaultCleartextPath(directoryCleartextPath);
            var cacheKey = parent + "\\0" + (pattern ?? "*");
            if (_placeholderListCache.TryGetValue(cacheKey, out var hit)
                && DateTime.UtcNow - hit.Utc < PlaceholderListCacheTtl)
            {
                placeholders = hit.Items;
                return true;
            }

            // Offload await continuations off the CfAPI callback thread when callers use GetResult.
            var nodes = Task.Run(
                    () => session.ListNodesAsync(parent).ConfigureAwait(false).GetAwaiter().GetResult())
                .GetAwaiter().GetResult();
            placeholders = BuildImmediateChildPlaceholdersFromNodes(parent, nodes, pattern);
            _placeholderListCache[cacheKey] = (DateTime.UtcNow, placeholders);
            return true;
        }
        catch
        {
            placeholders = Array.Empty<CloudFilesPlaceholder>();
            return false;
        }
    }'''
# fix cacheKey - want real \0 in C# string
new = new.replace('parent + "\\\\0" +', 'parent + "\\0" +')
t = t[:m.start()] + new + t[m.end():]
p.write_text(t.replace("\n", "\r\n"), encoding="utf-8")
print("ListNodes cache OK")

# Add unit test for TryMapVaultCleartextToFsPath
tp = Path(r"C:\Users\guill\Dev\cryptomako\windows\tests\CryptoMako.Vault.Tests\CfApiFetchPlaceholdersTests.cs")
tt = tp.read_text(encoding="utf-8").replace("\r\n", "\n")
if "TryMapVaultCleartextToFsPath" not in tt:
    insert = '''
    [Theory]
    [InlineData("C:\\\\sr", "/", "C:\\\\sr")]
    [InlineData("C:\\\\sr", "/Backups/MONSTER", "C:\\\\sr\\\\Backups\\\\MONSTER")]
    [InlineData("C:\\\\sr", "../x", null)]
    public void TryMapVaultCleartextToFsPath_MapsOrRejects(string root, string vault, string? expected)
    {
        var got = CloudFilesProvider.TryMapVaultCleartextToFsPath(root, vault);
        if (expected is null)
            Assert.Null(got);
        else
            Assert.Equal(Path.GetFullPath(expected), got);
    }
}
'''
    if not tt.rstrip().endswith("}"):
        raise SystemExit("test file end odd")
    # replace final closing brace of class
    idx = tt.rstrip().rfind("}")
    tt = tt[:idx] + insert
    tp.write_text(tt.replace("\n", "\r\n"), encoding="utf-8")
    print("test added")
else:
    print("test already present")