using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace CryptoMako.Vault;

/// <summary>
/// Conflict-safe uploads (shared rule across CryptoMako platforms):
/// overwriting a file sends If-Match with the ETag seen when it was downloaded or listed;
/// creating a file sends If-None-Match: *. When the server refuses (HTTP 412), the server's copy
/// stays and ours is uploaded as "name (Conflict from &lt;device&gt; YYYY-MM-DD HHmm).ext".
/// Providers that reject conditional headers fall back to HEAD + ETag comparison.
/// </summary>
public sealed partial class VaultSession
{
    private readonly ConcurrentDictionary<string, string> _knownETags = new(StringComparer.Ordinal);

    /// <summary>Device name used in conflict-copy names (default: this PC's name).</summary>
    public string? ConflictDeviceName { get; set; }

    /// <summary>Clock used for conflict-copy timestamps (local time). Tests override it.</summary>
    public Func<DateTime> ConflictClock { get; set; } = () => DateTime.Now;

    /// <summary>Conflict copies written by this session (cleartext vault paths), newest last.</summary>
    public IReadOnlyList<string> ConflictCopies => _conflictCopies;
    private readonly List<string> _conflictCopies = new();

    /// <summary>Optional sink for conflict notices (CLI stderr, app log).</summary>
    public Action<string>? ConflictNotice { get; set; }

    internal void RememberETag(string key, string? etag)
    {
        var n = ConditionalPut.NormalizeETag(etag);
        if (n is not null)
            _knownETags[key] = n;
    }

    /// <summary>
    /// Listing records an ETag only when none is known yet. The upload path lists the directory
    /// itself, and a fresh listing ETag must not hide a change made since the download/listing
    /// the local copy was based on.
    /// </summary>
    internal void RememberListedETag(string key, string? etag)
    {
        var n = ConditionalPut.NormalizeETag(etag);
        if (n is not null)
            _knownETags.TryAdd(key, n);
    }
    internal void ForgetETag(string key) => _knownETags.TryRemove(key, out _);

    /// <summary>Builds "name (Conflict from device YYYY-MM-DD HHmm).ext"; '/' and ':' are stripped from the device.</summary>
    public static string ConflictCopyName(string cleartextName, string deviceName, DateTime localTime, int attempt = 0)
    {
        var device = (deviceName ?? "").Replace("/", "").Replace(":", "").Trim();
        if (device.Length == 0) device = "this PC";
        var stamp = localTime.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
        var suffix = attempt <= 0 ? "" : " " + (attempt + 1).ToString(CultureInfo.InvariantCulture);
        var ext = Path.GetExtension(cleartextName);
        // Dotfiles such as ".bashrc" have no extension.
        if (ext.Length == cleartextName.Length) ext = "";
        var stem = cleartextName[..(cleartextName.Length - ext.Length)];
        return $"{stem} (Conflict from {device} {stamp}{suffix}){ext}";
    }

    /// <summary>True for "name (Conflict from device YYYY-MM-DD HHmm)[ N].ext"; sync-mode prune keeps these.</summary>
    public static bool IsConflictCopyName(string cleartextName) =>
        System.Text.RegularExpressions.Regex.IsMatch(cleartextName, @" \(Conflict from .+ \d{4}-\d{2}-\d{2} \d{4}( \d+)?\)(\.[^.]*)?$");

    private string DeviceNameForConflict()
    {
        var d = ConflictDeviceName;
        if (string.IsNullOrWhiteSpace(d)) d = Environment.MachineName;
        return d ?? "this PC";
    }

    private volatile bool _noConditionalHeaders;

    /// <summary>Conditional put with fallback when the provider rejects the conditional headers.</summary>
    private async Task<string?> ConditionalPutAsync(string key, byte[] data, PutCondition condition, CancellationToken ct)
    {
        if (_noConditionalHeaders)
            return await ConditionalPut.HeadCompareThenPutAsync(_store, key, data, condition, ct).ConfigureAwait(false);
        try
        {
            return await _store.PutObjectConditionalAsync(key, data, condition, ct).ConfigureAwait(false);
        }
        catch (ConditionalRequestsUnsupportedException)
        {
            _noConditionalHeaders = true;
            return await ConditionalPut.HeadCompareThenPutAsync(_store, key, data, condition, ct).ConfigureAwait(false);
        }
    }

    private async Task<string?> CurrentETagAsync(string key, CancellationToken ct)
    {
        try { return ConditionalPut.NormalizeETag((await _store.HeadObjectAsync(key, ct).ConfigureAwait(false)).ETag); }
        catch (ObjectNotFoundException) { return null; }
    }

    /// <summary>
    /// Writes ciphertext for <paramref name="cleartextName"/> in <paramref name="parentDirId"/> safely.
    /// Existing file: If-Match the ETag from the last download/listing. New file: If-None-Match: *.
    /// On conflict the server copy is kept and the new content goes to a conflict copy.
    /// Returns the node actually written and whether it is a conflict copy.
    /// </summary>
    private async Task<(VaultNode Node, bool Conflict)> PutCiphertextSafeAsync(
        string parentDirId,
        string cleartextName,
        byte[] ciphertext,
        CancellationToken ct)
    {
        var name = cleartextName.Trim();
        var siblings = await ListDirAsync(parentDirId, ct).ConfigureAwait(false);
        var existing = siblings.FirstOrDefault(n => n.CleartextName == name);

        if (existing is not null && existing.Kind != NodeKind.File)
            throw new InvalidOperationException($"not a file: {name}");

        PutCondition condition;
        if (existing is null)
        {
            condition = PutCondition.CreateOnly;
        }
        else
        {
            var etag = _knownETags.TryGetValue(existing.CiphertextKey, out var known)
                ? known
                : await CurrentETagAsync(existing.CiphertextKey, ct).ConfigureAwait(false);
            condition = etag is null ? PutCondition.Unconditional : PutCondition.IfMatch(etag);
        }

        // Overwrite the existing object's own key (which may be an older unpadded name form);
        // a new file goes to the name computed for it.
        var target = existing is null
            ? CiphertextTarget(parentDirId, name)
            : new CipherTarget("", existing.CipherName, existing.CiphertextKey, null);
        try
        {
            if (existing is null && target.NameKey is not null)
                await ConditionalPutAsync(target.NameKey, Encoding.UTF8.GetBytes(target.EncName), PutCondition.CreateOnly, ct).ConfigureAwait(false);
            string? newETag;
            if (condition.IsConditional)
                newETag = await ConditionalPutAsync(target.ContentKey, ciphertext, condition, ct).ConfigureAwait(false);
            else
            {
                // Provider gives no ETags at all: cannot compare; write (legacy behaviour).
                await _store.PutObjectAsync(target.ContentKey, ciphertext, ct).ConfigureAwait(false);
                newETag = null;
            }
            if (newETag is null) newETag = await CurrentETagAsync(target.ContentKey, ct).ConfigureAwait(false);
            RememberETag(target.ContentKey, newETag);
            return (MakeFileNode(name, parentDirId, target, ciphertext.Length, newETag), false);
        }
        catch (PreconditionFailedException)
        {
            // Keep the server's copy; upload ours under a conflict name (create-only).
        }

        var taken = siblings.Select(s => s.CleartextName).ToHashSet(StringComparer.Ordinal);
        var now = ConflictClock();
        for (var attempt = 0; ; attempt++)
        {
            var conflictName = ConflictCopyName(name, DeviceNameForConflict(), now, attempt);
            if (taken.Contains(conflictName)) continue;
            var ct2 = CiphertextTarget(parentDirId, conflictName);
            try
            {
                if (ct2.NameKey is not null)
                    await ConditionalPutAsync(ct2.NameKey, Encoding.UTF8.GetBytes(ct2.EncName), PutCondition.CreateOnly, ct).ConfigureAwait(false);
                var etag2 = await ConditionalPutAsync(ct2.ContentKey, ciphertext, PutCondition.CreateOnly, ct).ConfigureAwait(false);
                if (etag2 is null) etag2 = await CurrentETagAsync(ct2.ContentKey, ct).ConfigureAwait(false);
                RememberETag(ct2.ContentKey, etag2);
                lock (_conflictCopies) _conflictCopies.Add(conflictName);
                ConflictNotice?.Invoke($"\"{name}\" changed on the server; kept the server copy and saved yours as \"{conflictName}\".");
                return (MakeFileNode(conflictName, parentDirId, ct2, ciphertext.Length, etag2), true);
            }
            catch (PreconditionFailedException)
            {
                taken.Add(conflictName);
            }
        }
    }


    /// <summary>Conditional put of a local ciphertext file (streamed), with the same fallback as <see cref="ConditionalPutAsync"/>.</summary>
    private async Task<string?> ConditionalPutFileAsync(string key, string cipherFilePath, PutCondition condition, CancellationToken ct)
    {
        if (_noConditionalHeaders)
            return await ConditionalPut.HeadCompareThenPutFromFileAsync(_store, key, cipherFilePath, condition, ct).ConfigureAwait(false);
        try
        {
            return await _store.PutObjectConditionalFromFileAsync(key, cipherFilePath, condition, ct).ConfigureAwait(false);
        }
        catch (ConditionalRequestsUnsupportedException)
        {
            _noConditionalHeaders = true;
            return await ConditionalPut.HeadCompareThenPutFromFileAsync(_store, key, cipherFilePath, condition, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// File-streamed form of <see cref="PutCiphertextSafeAsync"/>: same conflict rules, but the
    /// ciphertext is read from <paramref name="cipherFilePath"/> and streamed to the store, so
    /// memory does not depend on the file size.
    /// </summary>
    private async Task<(VaultNode Node, bool Conflict)> PutCiphertextFileSafeAsync(
        string parentDirId,
        string cleartextName,
        string cipherFilePath,
        long cipherLength,
        CancellationToken ct)
    {
        var name = cleartextName.Trim();
        var siblings = await ListDirAsync(parentDirId, ct).ConfigureAwait(false);
        var existing = siblings.FirstOrDefault(n => n.CleartextName == name);

        if (existing is not null && existing.Kind != NodeKind.File)
            throw new InvalidOperationException($"not a file: {name}");

        PutCondition condition;
        if (existing is null)
        {
            condition = PutCondition.CreateOnly;
        }
        else
        {
            var etag = _knownETags.TryGetValue(existing.CiphertextKey, out var known)
                ? known
                : await CurrentETagAsync(existing.CiphertextKey, ct).ConfigureAwait(false);
            condition = etag is null ? PutCondition.Unconditional : PutCondition.IfMatch(etag);
        }

        var target = existing is null
            ? CiphertextTarget(parentDirId, name)
            : new CipherTarget("", existing.CipherName, existing.CiphertextKey, null);
        try
        {
            if (existing is null && target.NameKey is not null)
                await ConditionalPutAsync(target.NameKey, Encoding.UTF8.GetBytes(target.EncName), PutCondition.CreateOnly, ct).ConfigureAwait(false);
            string? newETag;
            if (condition.IsConditional)
                newETag = await ConditionalPutFileAsync(target.ContentKey, cipherFilePath, condition, ct).ConfigureAwait(false);
            else
            {
                // Provider gives no ETags at all: cannot compare; write (legacy behaviour).
                await _store.PutObjectAsync(target.ContentKey, cipherFilePath, ct).ConfigureAwait(false);
                newETag = null;
            }
            if (newETag is null) newETag = await CurrentETagAsync(target.ContentKey, ct).ConfigureAwait(false);
            RememberETag(target.ContentKey, newETag);
            return (MakeFileNode(name, parentDirId, target, cipherLength, newETag), false);
        }
        catch (PreconditionFailedException)
        {
            // Keep the server's copy; upload ours under a conflict name (create-only).
        }

        var taken = siblings.Select(s => s.CleartextName).ToHashSet(StringComparer.Ordinal);
        var now = ConflictClock();
        for (var attempt = 0; ; attempt++)
        {
            var conflictName = ConflictCopyName(name, DeviceNameForConflict(), now, attempt);
            if (taken.Contains(conflictName)) continue;
            var ct2 = CiphertextTarget(parentDirId, conflictName);
            try
            {
                if (ct2.NameKey is not null)
                    await ConditionalPutAsync(ct2.NameKey, Encoding.UTF8.GetBytes(ct2.EncName), PutCondition.CreateOnly, ct).ConfigureAwait(false);
                var etag2 = await ConditionalPutFileAsync(ct2.ContentKey, cipherFilePath, PutCondition.CreateOnly, ct).ConfigureAwait(false);
                if (etag2 is null) etag2 = await CurrentETagAsync(ct2.ContentKey, ct).ConfigureAwait(false);
                RememberETag(ct2.ContentKey, etag2);
                lock (_conflictCopies) _conflictCopies.Add(conflictName);
                ConflictNotice?.Invoke($"\"{name}\" changed on the server; kept the server copy and saved yours as \"{conflictName}\".");
                return (MakeFileNode(conflictName, parentDirId, ct2, cipherLength, etag2), true);
            }
            catch (PreconditionFailedException)
            {
                taken.Add(conflictName);
            }
        }
    }
    private sealed record CipherTarget(string EncName, string Display, string ContentKey, string? NameKey);

    private CipherTarget CiphertextTarget(string parentDirId, string name)
    {
        return WithCryptor(cryptor =>
        {
            var encName = cryptor.EncryptFileName(name, Encoding.UTF8.GetBytes(parentDirId)) + ".c9r";
            var parentPrefix = DirLayout.CiphertextDirectoryPrefix(Prefix, cryptor, parentDirId);
            if (encName.Length > Metadata.ShorteningThreshold)
            {
                var shortName = DirLayout.ShortenedName(encName);
                var folder = parentPrefix + shortName + "/";
                return new CipherTarget(encName, shortName, folder + "contents.c9r", folder + "name.c9s");
            }
            return new CipherTarget(encName, encName, parentPrefix + encName, null);
        });
    }

    private static VaultNode MakeFileNode(string name, string parentDirId, CipherTarget t, long size, string? etag) => new()
    {
        CleartextName = name,
        Kind = NodeKind.File,
        CipherName = t.Display,
        ParentDirId = parentDirId,
        CiphertextKey = t.ContentKey,
        Size = size,
        ETag = etag,
    };
}
