from pathlib import Path
import re

p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.CfApi\CloudFilesProvider.cs")
t = p.read_text(encoding="utf-8")
nl = "\r\n" if "\r\n" in t else "\n"

# 1) Add hydrate cache fields next to placeholder list cache
if "_hydrateCache" not in t:
    old = "    private static readonly TimeSpan PlaceholderListCacheTtl = TimeSpan.FromSeconds(5);"
    if old not in t:
        raise SystemExit("PlaceholderListCacheTtl missing")
    new = old + nl + (
        "    // Decrypted cleartext cache for FETCH_DATA ranges (PDF readers issue many small reads)." + nl +
        "    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Utc, byte[] Clear)> _hydrateCache = new(StringComparer.OrdinalIgnoreCase);" + nl +
        "    private static readonly TimeSpan HydrateCacheTtl = TimeSpan.FromMinutes(2);" + nl +
        "    private static readonly long HydrateCacheMaxBytes = 64L * 1024 * 1024;" + nl +
        "    private static long _hydrateCacheBytes;"
    )
    t = t.replace(old, new, 1)

# 2) Replace OnFetchData body with cached version
pat = re.compile(
    r"    private static void OnFetchData\(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters\)\s*"
    r"\{.*?^\    \}",
    re.M | re.S,
)
m = pat.search(t)
if not m:
    raise SystemExit("OnFetchData not found")
print("OnFetchData at", m.start(), "len", len(m.group(0)))

new_fetch = r'''    private static void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var provider = FromContext(info);
        try
        {
            var path = ReadFileIdentityPath(info)
                ?? throw new InvalidOperationException("missing FileIdentity");
            path = path.TrimEnd('\0').Trim();
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("empty FileIdentity");
            if (provider?.Session is null)
                throw new InvalidOperationException("no vault session");

            // Offload vault I/O so CfAPI filter threads are not pinned on S3 awaits
            // (deadlocks / starvation with Backup Sync workers on the same HttpClient).
            // Cache decrypted cleartext: Explorer / PDF readers issue many FETCH_DATA ranges;
            // without a cache each range re-Cats the entire object and times out on binaries.
            var session = provider.Session;
            var cacheKey = NormalizeVaultCleartextPath(path);
            byte[] clear;
            if (_hydrateCache.TryGetValue(cacheKey, out var hit)
                && DateTime.UtcNow - hit.Utc < HydrateCacheTtl
                && hit.Clear is { Length: > 0 } or { Length: 0 })
            {
                clear = hit.Clear;
            }
            else
            {
                using var fetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
                clear = Task.Run(
                        () => session.CatAsync(path, fetchCts.Token).ConfigureAwait(false).GetAwaiter().GetResult(),
                        fetchCts.Token)
                    .GetAwaiter().GetResult();
                TryPutHydrateCache(cacheKey, clear);
            }

            var offset = parameters.FetchData.RequiredFileOffset;
            var length = parameters.FetchData.RequiredLength;
            // EOF: Windows may ask at offset==Length with length>0 after estimating size.
            if (offset < 0 || offset > clear.LongLength)
                throw new InvalidOperationException("bad fetch offset " + offset + " len=" + clear.LongLength);
            var available = clear.LongLength - offset;
            var toSend = (long)Math.Min((ulong)available, length > 0 ? (ulong)length : (ulong)available);
            if (toSend < 0) toSend = 0;

            // Transfer in chunks so large PDFs report progress and stay under pinned-buffer limits.
            const int maxChunk = 4 * 1024 * 1024;
            long sent = 0;
            while (sent < toSend)
            {
                var chunk = (int)Math.Min(maxChunk, toSend - sent);
                var slice = new byte[chunk];
                try
                {
                    if (chunk > 0)
                        Buffer.BlockCopy(clear, (int)(offset + sent), slice, 0, chunk);

                    var handle = GCHandle.Alloc(slice, GCHandleType.Pinned);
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
                                CompletionStatus = NTStatus.STATUS_SUCCESS,
                                Buffer = handle.AddrOfPinnedObject(),
                                Offset = offset + sent,
                                Length = chunk,
                            });
                        CfExecute(opInfo, ref opParams).ThrowIfFailed();
                    }
                    finally
                    {
                        handle.Free();
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(slice);
                }
                sent += chunk;
            }

            // Empty success transfer when toSend==0 (EOF).
            if (toSend == 0)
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
                        CompletionStatus = NTStatus.STATUS_SUCCESS,
                        Buffer = IntPtr.Zero,
                        Offset = offset,
                        Length = 0,
                    });
                CfExecute(opInfo, ref opParams).ThrowIfFailed();
            }
        }
        catch (Exception ex)
        {
            try
            {
                AppendFetchDiag("FETCH_DATA fail path=" + (ReadFileIdentityPath(info) ?? "?") +
                    " off=" + parameters.FetchData.RequiredFileOffset +
                    " len=" + parameters.FetchData.RequiredLength +
                    " ex=" + ex.GetType().Name + ": " + ex.Message.Replace('\n', ' '));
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

    private static void TryPutHydrateCache(string cacheKey, byte[] clear)
    {
        try
        {
            // Bound memory: drop oldest-ish entries when over cap (best-effort).
            while (_hydrateCacheBytes + clear.LongLength > HydrateCacheMaxBytes && !_hydrateCache.IsEmpty)
            {
                var victim = _hydrateCache.Keys.FirstOrDefault();
                if (victim is null) break;
                if (_hydrateCache.TryRemove(victim, out var old) && old.Clear is not null)
                    Interlocked.Add(ref _hydrateCacheBytes, -old.Clear.LongLength);
            }
            _hydrateCache[cacheKey] = (DateTime.UtcNow, clear);
            Interlocked.Add(ref _hydrateCacheBytes, clear.LongLength);
        }
        catch { /* cache is best-effort */ }
    }

    private static void InvalidateHydrateCache(string? vaultPath)
    {
        if (string.IsNullOrWhiteSpace(vaultPath)) return;
        try
        {
            var key = NormalizeVaultCleartextPath(vaultPath);
            if (_hydrateCache.TryRemove(key, out var old) && old.Clear is not null)
                Interlocked.Add(ref _hydrateCacheBytes, -old.Clear.LongLength);
        }
        catch { /* ignore */ }
    }'''

# Fix pattern `hit.Clear is { Length: > 0 } or { Length: 0 }` - that's always true for non-null.
# Simpler: just check hit.Clear is not null
new_fetch = new_fetch.replace(
    "&& hit.Clear is { Length: > 0 } or { Length: 0 }",
    "&& hit.Clear is not null")

new_fetch = new_fetch.replace("\n", nl)
t = t[:m.start()] + new_fetch + t[m.end():]

# 3) Invalidate cache on NotifyFileClose write-back / delete / rename
# After successful write-back in OnNotifyFileClose
if "InvalidateHydrateCache(vaultPath)" not in t:
    old_close = """            var ok = TryWriteBackCleartext(provider.Session, vaultPath, clear);
            if (ok)
                TryMarkPlaceholderInSync(fsPath);"""
    if old_close in t:
        t = t.replace(old_close, """            var ok = TryWriteBackCleartext(provider.Session, vaultPath, clear);
            if (ok)
            {
                InvalidateHydrateCache(vaultPath);
                TryMarkPlaceholderInSync(fsPath);
            }""", 1)
        print("close invalidate OK")
    else:
        print("WARN close pattern missing")

# OnNotifyDelete after resolve path
old_del = """        var path = provider?.ResolveVaultPathFromCallback(info);
        var ok = TryDeleteFromVault(provider?.Session, path);
        AckDelete(info, ok);"""
if old_del in t:
    t = t.replace(old_del, """        var path = provider?.ResolveVaultPathFromCallback(info);
        var ok = TryDeleteFromVault(provider?.Session, path);
        if (ok) InvalidateHydrateCache(path);
        AckDelete(info, ok);""", 1)
    print("delete invalidate OK")

p.write_text(t, encoding="utf-8", newline="")
print("lines", len(t.splitlines()))
# sanity: no double spacing in first 30 non-empty ratio
lines = t.splitlines()
print("OnFetchData count", t.count("private static void OnFetchData"))
print("TryPutHydrateCache count", t.count("TryPutHydrateCache"))