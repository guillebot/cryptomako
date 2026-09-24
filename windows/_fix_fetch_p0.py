from pathlib import Path

# --- Cryptor: EstimateCleartextSize ---
cryptor = Path("windows/src/CryptoMako.Vault/Cryptor.cs")
ct = cryptor.read_text(encoding="utf-8")
needle = "    public byte[] DecryptContent(ReadOnlySpan<byte> ciphertext)"
insert = '''    /// <summary>
    /// Cleartext payload length implied by Cryptomator format-8 ciphertext length
    /// (header + per-chunk nonce/tag overhead). Used for CfAPI placeholder FileSize
    /// so Explorer triggers FETCH_DATA with a non-zero logical size.
    /// </summary>
    public static long EstimateCleartextSize(long ciphertextLength)
    {
        if (ciphertextLength < FileHeaderSize)
            return 0;
        long remaining = ciphertextLength - FileHeaderSize;
        long clear = 0;
        const int maxCipherChunk = NonceLen + CleartextChunkSize + TagLen;
        const int overhead = NonceLen + TagLen;
        while (remaining > 0)
        {
            var thisLen = Math.Min(remaining, maxCipherChunk);
            if (thisLen <= overhead)
                break;
            clear += thisLen - overhead;
            remaining -= thisLen;
        }
        return clear;
    }

'''
if "EstimateCleartextSize" not in ct:
    if needle not in ct:
        raise SystemExit("DecryptContent not found")
    ct = ct.replace(needle, insert + needle, 1)
    cryptor.write_text(ct, encoding="utf-8", newline="\n")
    print("OK Cryptor.EstimateCleartextSize")
else:
    print("SKIP Cryptor already has EstimateCleartextSize")

# --- VaultSession: ListNodesAsync ---
vs = Path("windows/src/CryptoMako.Vault/VaultSession.cs")
vt = vs.read_text(encoding="utf-8")
if "ListNodesAsync" not in vt:
    anchor = "    public async Task<byte[]> CatAsync(string cleartextPath, CancellationToken ct = default)"
    method = '''    /// <summary>One-level listing with node metadata (includes ciphertext Size for placeholder FileSize).</summary>
    public async Task<IReadOnlyList<VaultNode>> ListNodesAsync(
        string cleartextPath = "/",
        CancellationToken ct = default)
    {
        var startPath = Normalize(cleartextPath);
        var startDirId = await ResolveDirIdAsync(startPath, ct).ConfigureAwait(false);
        return await ListDirAsync(startDirId, ct).ConfigureAwait(false);
    }

'''
    if anchor not in vt:
        raise SystemExit("CatAsync anchor not found")
    vt = vt.replace(anchor, method + anchor, 1)
    vs.write_text(vt, encoding="utf-8", newline="\n")
    print("OK VaultSession.ListNodesAsync")
else:
    print("SKIP ListNodesAsync")

# --- CloudFilesProvider: BuildImmediate from nodes with sizes; TryList uses ListNodesAsync; OnFetchData harden ---
cf = Path("windows/src/CryptoMako.CfApi/CloudFilesProvider.cs")
c = cf.read_text(encoding="utf-8")

# Replace BuildImmediateChildPlaceholders string-based FileSize = null with size-aware overload
old_build = '''    public static IReadOnlyList<CloudFilesPlaceholder> BuildImmediateChildPlaceholders(
        string parentVaultPath,
        IEnumerable<string> listEntries,
        string? pattern = null)
    {
        var parent = NormalizeVaultCleartextPath(parentVaultPath);
        var parentRel = parent == "/" ? "" : parent.TrimStart('/');
        var list = new List<CloudFilesPlaceholder>();
        foreach (var e in listEntries)
        {
            if (string.IsNullOrWhiteSpace(e)) continue;
            if (e.Contains(" ->", StringComparison.Ordinal)) continue;
            var isDir = e.EndsWith("/", StringComparison.Ordinal);
            var name = (isDir ? e.TrimEnd('/') : e).Trim().TrimStart('/', '\\\\');
            if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\\\'))
                continue;
            if (!MatchesFetchPattern(name, pattern))
                continue;
            var full = string.IsNullOrEmpty(parentRel) ? name : parentRel + "/" + name;
            list.Add(new CloudFilesPlaceholder
            {
                CleartextRelativePath = full,
                CiphertextKey = "",
                IsDirectory = isDir,
                FileSize = isDir ? 0 : null,
            });
        }
        return list;
    }
'''
# File may use single backslash in char - read actual
start = c.find("    public static IReadOnlyList<CloudFilesPlaceholder> BuildImmediateChildPlaceholders(")
if start < 0:
    raise SystemExit("BuildImmediate not found")
# find end of this method - next /// summary or next public/private static void OnFetch
end = c.find("    /// <summary>True when <paramref name=\"fileName\"/> matches", start)
if end < 0:
    end = c.find("    public static bool MatchesFetchPattern", start)
if end < 0:
    raise SystemExit("end of BuildImmediate not found")

new_build = r'''    public static IReadOnlyList<CloudFilesPlaceholder> BuildImmediateChildPlaceholders(
        string parentVaultPath,
        IEnumerable<string> listEntries,
        string? pattern = null)
    {
        var parent = NormalizeVaultCleartextPath(parentVaultPath);
        var parentRel = parent == "/" ? "" : parent.TrimStart('/');
        var list = new List<CloudFilesPlaceholder>();
        foreach (var e in listEntries)
        {
            if (string.IsNullOrWhiteSpace(e)) continue;
            if (e.Contains(" ->", StringComparison.Ordinal)) continue;
            var isDir = e.EndsWith("/", StringComparison.Ordinal);
            var name = (isDir ? e.TrimEnd('/') : e).Trim().TrimStart('/', '\\');
            if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\'))
                continue;
            if (!MatchesFetchPattern(name, pattern))
                continue;
            var full = string.IsNullOrEmpty(parentRel) ? name : parentRel + "/" + name;
            list.Add(new CloudFilesPlaceholder
            {
                CleartextRelativePath = full,
                CiphertextKey = "",
                IsDirectory = isDir,
                // Unknown size: leave null so CreatePlaceholders can still set 0 — prefer BuildFromNodes.
                FileSize = isDir ? 0 : null,
            });
        }
        return list;
    }

    /// <summary>
    /// Builds placeholders from <see cref="VaultNode"/> list so file placeholders carry a
    /// non-zero logical <see cref="CloudFilesPlaceholder.FileSize"/> (estimated cleartext).
    /// Size-0 + MARK_IN_SYNC placeholders look like empty hydrated files and skip FETCH_DATA.
    /// </summary>
    public static IReadOnlyList<CloudFilesPlaceholder> BuildImmediateChildPlaceholdersFromNodes(
        string parentVaultPath,
        IEnumerable<VaultNode> nodes,
        string? pattern = null)
    {
        var parent = NormalizeVaultCleartextPath(parentVaultPath);
        var parentRel = parent == "/" ? "" : parent.TrimStart('/');
        var list = new List<CloudFilesPlaceholder>();
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Symlink) continue;
            var isDir = n.Kind == NodeKind.Directory;
            var name = n.CleartextName?.Trim() ?? "";
            if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\'))
                continue;
            if (!MatchesFetchPattern(name, pattern))
                continue;
            var full = string.IsNullOrEmpty(parentRel) ? name : parentRel + "/" + name;
            long? fileSize = null;
            if (!isDir)
            {
                var cipherLen = n.Size ?? 0;
                var estimated = Cryptor.EstimateCleartextSize(cipherLen);
                // Prefer estimated cleartext; if ciphertext length unknown, use 1 so CfAPI
                // still treats the placeholder as dehydrated (size 0 => empty in-sync file).
                fileSize = estimated > 0 ? estimated : (cipherLen > 0 ? cipherLen : 1);
            }
            else
            {
                fileSize = 0;
            }
            list.Add(new CloudFilesPlaceholder
            {
                CleartextRelativePath = full,
                CiphertextKey = n.CiphertextKey ?? "",
                IsDirectory = isDir,
                FileSize = fileSize,
            });
        }
        return list;
    }

'''
c = c[:start] + new_build + c[end:]

# TryListImmediatePlaceholders: use ListNodesAsync + BuildFromNodes
old_try = '''            var parent = NormalizeVaultCleartextPath(directoryCleartextPath);
            // Offload await continuations off the CfAPI callback thread when callers use GetResult.
            var entries = Task.Run(
                    () => session.ListAsync(parent, recursive: false).ConfigureAwait(false).GetAwaiter().GetResult())
                .GetAwaiter().GetResult();
            placeholders = BuildImmediateChildPlaceholders(parent, entries, pattern);
            return true;'''
new_try = '''            var parent = NormalizeVaultCleartextPath(directoryCleartextPath);
            // Offload await continuations off the CfAPI callback thread when callers use GetResult.
            var nodes = Task.Run(
                    () => session.ListNodesAsync(parent).ConfigureAwait(false).GetAwaiter().GetResult())
                .GetAwaiter().GetResult();
            placeholders = BuildImmediateChildPlaceholdersFromNodes(parent, nodes, pattern);
            return true;'''
if old_try not in c:
    raise SystemExit("TryList block not found")
c = c.replace(old_try, new_try, 1)

# RefreshDirectoryAsync also uses BuildImmediateChildPlaceholders from ListAsync strings
old_ref = '''        var entries = await Session.ListAsync(parent, recursive: false, ct).ConfigureAwait(false);
        var children = BuildImmediateChildPlaceholders(parent, entries);'''
new_ref = '''        var nodes = await Session.ListNodesAsync(parent, ct).ConfigureAwait(false);
        var children = BuildImmediateChildPlaceholdersFromNodes(parent, nodes);'''
if old_ref not in c:
    print("WARN RefreshDirectory block not exact")
else:
    c = c.replace(old_ref, new_ref, 1)
    print("OK RefreshDirectory")

# OnFetchData: timeout + diag log + ensure we transfer based on clear length
old_fetch_start = '''    private static void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var provider = FromContext(info);
        try
        {
            var path = ReadFileIdentityPath(info)
                ?? throw new InvalidOperationException("missing FileIdentity");
            if (provider?.Session is null)
                throw new InvalidOperationException("no vault session");

            // Offload vault I/O so CfAPI filter threads are not pinned on S3 awaits
            // (deadlocks / starvation with Backup Sync workers on the same HttpClient).
            var session = provider.Session;
            var clear = Task.Run(
                    () => session.CatAsync(path).ConfigureAwait(false).GetAwaiter().GetResult())
                .GetAwaiter().GetResult();
'''

new_fetch_start = '''    private static void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var provider = FromContext(info);
        try
        {
            var path = ReadFileIdentityPath(info)
                ?? throw new InvalidOperationException("missing FileIdentity");
            path = path.TrimEnd('\\0').Trim();
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("empty FileIdentity");
            if (provider?.Session is null)
                throw new InvalidOperationException("no vault session");

            // Offload vault I/O so CfAPI filter threads are not pinned on S3 awaits
            // (deadlocks / starvation with Backup Sync workers on the same HttpClient).
            var session = provider.Session;
            using var fetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var clear = Task.Run(
                    () => session.CatAsync(path, fetchCts.Token).ConfigureAwait(false).GetAwaiter().GetResult(),
                    fetchCts.Token)
                .GetAwaiter().GetResult();
'''

if old_fetch_start not in c:
    raise SystemExit("OnFetchData start not found")
c = c.replace(old_fetch_start, new_fetch_start, 1)

old_catch = '''        catch (Exception)
        {
            try
            {
                var opInfo = new CF_OPERATION_INFO
                {
                    StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
                    Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                    ConnectionKey = info.ConnectionKey,
                    TransferKey = info.TransferKey,
                };
                var opParams = CF_OPERATION_PARAMETERS.Create(
                    new CF_OPERATION_PARAMETERS.TRANSFERDATA
                    {
                        Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                        CompletionStatus = new NTStatus(unchecked((int)0xC000CF18)),
                        Buffer = IntPtr.Zero,
                        Offset = parameters.FetchData.RequiredFileOffset,
                        Length = 0,
                    });
                CfExecute(opInfo, ref opParams);
            }
            catch { /* fail closed */ }
        }
    }

    private static void OnCancelFetchData'''

new_catch = '''        catch (Exception ex)
        {
            try
            {
                AppendFetchDiag("FETCH_DATA fail path=" + (ReadFileIdentityPath(info) ?? "?") +
                    " off=" + parameters.FetchData.RequiredFileOffset +
                    " len=" + parameters.FetchData.RequiredLength +
                    " ex=" + ex.GetType().Name + ": " + ex.Message.Replace('\\n', ' '));
            }
            catch { /* ignore diag */ }
            try
            {
                var opInfo = new CF_OPERATION_INFO
                {
                    StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
                    Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                    ConnectionKey = info.ConnectionKey,
                    TransferKey = info.TransferKey,
                };
                var opParams = CF_OPERATION_PARAMETERS.Create(
                    new CF_OPERATION_PARAMETERS.TRANSFERDATA
                    {
                        Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                        CompletionStatus = new NTStatus(unchecked((int)0xC000CF18)),
                        Buffer = IntPtr.Zero,
                        Offset = parameters.FetchData.RequiredFileOffset,
                        Length = 0,
                    });
                CfExecute(opInfo, ref opParams);
            }
            catch { /* fail closed */ }
        }
    }

    private static void AppendFetchDiag(string line)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CryptoMako");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "fetch-diag.log");
            File.AppendAllText(path, DateTime.Now.ToString("s") + " " + line + Environment.NewLine);
        }
        catch { /* never throw from diag */ }
    }

    private static void OnCancelFetchData'''

if old_catch not in c:
    raise SystemExit("OnFetchData catch not found")
c = c.replace(old_catch, new_catch, 1)

# PopulateRootPlaceholdersAsync: set FileSize from estimate when we have string list only — better use ListNodes for non-recursive
old_pop = '''        var entries = await Session.ListAsync("/", recursive: recursive, ct).ConfigureAwait(false);
        var list = new List<CloudFilesPlaceholder>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
'''
# For recursive=false path, prefer nodes. Keep recursive string walk but set file size 1 minimum instead of 0.
c = c.replace(
    '''            // Do NOT CatAsync here — downloading every root file for size stalls Connect,
            // contends with Backup Sync / FETCH_DATA, and can leave Explorer on an empty root.
            // Placeholder size 0 is fine; FETCH_DATA supplies real bytes on hydrate.
            list.Add(new CloudFilesPlaceholder
            {
                CleartextRelativePath = full,
                CiphertextKey = "",
                IsDirectory = false,
                FileSize = 0,
            });''',
    '''            // Do NOT CatAsync here — downloading every root file for size stalls Connect.
            // Size must be non-zero so CfAPI treats the placeholder as dehydrated (size 0 +
            // MARK_IN_SYNC looks like an empty hydrated file and skips FETCH_DATA).
            list.Add(new CloudFilesPlaceholder
            {
                CleartextRelativePath = full,
                CiphertextKey = "",
                IsDirectory = false,
                FileSize = 1,
            });''',
    1,
)

# Non-recursive populate: use ListNodesAsync for accurate sizes
old_pop_entry = '''        var entries = await Session.ListAsync("/", recursive: recursive, ct).ConfigureAwait(false);
        var list = new List<CloudFilesPlaceholder>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
            if (e.Contains(" ->", StringComparison.Ordinal)) continue; // symlink display
            var isDir = e.EndsWith("/", StringComparison.Ordinal);
'''

new_pop_entry = '''        if (!recursive)
        {
            var nodes = await Session.ListNodesAsync("/", ct).ConfigureAwait(false);
            var children = BuildImmediateChildPlaceholdersFromNodes("/", nodes);
            return CreatePlaceholders(children);
        }

        var entries = await Session.ListAsync("/", recursive: true, ct).ConfigureAwait(false);
        var list = new List<CloudFilesPlaceholder>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
            if (e.Contains(" ->", StringComparison.Ordinal)) continue; // symlink display
            var isDir = e.EndsWith("/", StringComparison.Ordinal);
'''

if old_pop_entry not in c:
    print("WARN populate entry not found - check manually")
else:
    c = c.replace(old_pop_entry, new_pop_entry, 1)
    print("OK PopulateRoot non-recursive nodes")

cf.write_text(c, encoding="utf-8", newline="\n")
print("OK CloudFilesProvider fetch/size fixes")
print("done")
