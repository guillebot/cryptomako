namespace CryptoMako.CfApi;

/// <summary>
/// File-system side of "Remove from this PC when locked": keep files whose upload never finished
/// (copied out to a folder we show the user — never dropped), then delete the vault's local sync-root
/// tree (hydrated cleartext copies + placeholders) and its leftovers from earlier sessions.
/// Platform-neutral so it is unit-tested; Cloud Files unregister happens before this runs.
/// </summary>
public static class SyncRootRemoval
{
    /// <summary>
    /// Copies <paramref name="files"/> (absolute paths under <paramref name="syncRootPath"/>) into a new
    /// "&lt;vault&gt; &lt;timestamp&gt;" folder under <paramref name="unsyncedBaseDir"/>, keeping relative paths.
    /// Returns that folder, or null when nothing needed preserving. Throws if a copy fails (so the caller
    /// does not delete the source).
    /// </summary>
    public static string? PreserveFiles(string syncRootPath, IEnumerable<string> files, string unsyncedBaseDir,
        string vaultName, DateTimeOffset now)
    {
        var root = Path.GetFullPath(syncRootPath);
        var list = files.Where(File.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return null;
        var safe = new string((vaultName ?? "vault").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray()).Trim();
        if (safe.Length == 0) safe = "vault";
        var stamp = now.ToLocalTime().ToString("yyyy-MM-dd HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var target = Path.Combine(unsyncedBaseDir, $"{safe} {stamp}");
        for (var n = 2; Directory.Exists(target); n++)
            target = Path.Combine(unsyncedBaseDir, $"{safe} {stamp} {n}");
        Directory.CreateDirectory(target);
        foreach (var file in list)
        {
            var rel = file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? file[(root.Length + 1)..]
                : Path.GetFileName(file);
            var dest = Path.Combine(target, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: false);
        }
        return target;
    }

    /// <summary>
    /// Deletes <paramref name="path"/> recursively (read-only / pinned attributes cleared). When some
    /// entries can't be deleted, the remains are renamed to "&lt;path&gt;-removed-&lt;stamp&gt;" so the next
    /// connect starts clean and launch cleanup retries. Returns true when nothing is left at <paramref name="path"/>.
    /// </summary>
    public static bool DeleteTree(string path, DateTimeOffset? now = null)
    {
        if (!Directory.Exists(path)) return !File.Exists(path);
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(entry, FileAttributes.Normal); } catch { /* best effort */ }
            }
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch
        {
            try
            {
                var aside = path + "-removed-" + (now ?? DateTimeOffset.UtcNow).ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
                Directory.Move(path, aside);
                try { Directory.Delete(aside, recursive: true); } catch { /* retried at launch */ }
                return !Directory.Exists(path);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Fast "delete" of a big local tree: renames <paramref name="path"/> to "&lt;path&gt;-removed-&lt;stamp&gt;"
    /// (a directory rename, instant even for hundreds of thousands of placeholders) and returns that
    /// folder so the caller can delete it in the background. Returns null when <paramref name="path"/>
    /// does not exist or cannot be renamed (caller falls back to <see cref="DeleteTree"/>).
    /// </summary>
    public static string? MoveAsideForRemoval(string path, DateTimeOffset? now = null)
    {
        if (!Directory.Exists(path)) return null;
        var stamp = (now ?? DateTimeOffset.UtcNow).ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
        for (var n = 0; n < 100; n++)
        {
            var aside = path + "-removed-" + stamp + (n == 0 ? "" : "-" + n);
            if (Directory.Exists(aside)) continue;
            try
            {
                Directory.Move(path, aside);
                return aside;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        return null;
    }

    /// <summary>Best-effort background delete of folders moved aside (never blocks connect / lock / the shell gate).</summary>
    public static Task DeleteInBackgroundAsync(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (list.Count == 0) return Task.CompletedTask;
        return Task.Run(() =>
        {
            foreach (var p in list)
            {
                try { DeleteTree(p); } catch { /* retried at launch */ }
            }
        });
    }

    /// <summary>Earlier copies of this sync root (<c>&lt;root&gt;-dead-*</c> from reconnects, <c>&lt;root&gt;-removed-*</c>).</summary>
    public static IReadOnlyList<string> LeftoverDirs(string syncRootPath)
    {
        var full = Path.GetFullPath(syncRootPath).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Path.GetDirectoryName(full);
        var leaf = Path.GetFileName(full);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return Array.Empty<string>();
        return Directory.GetDirectories(parent)
            .Where(d =>
            {
                var name = Path.GetFileName(d);
                return name.StartsWith(leaf + "-dead-", StringComparison.OrdinalIgnoreCase)
                       || name.StartsWith(leaf + "-removed-", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
    }

    /// <summary>True when the sync root folder (or a leftover copy) still holds anything.</summary>
    public static bool HasLocalCopy(string syncRootPath)
    {
        try
        {
            if (Directory.Exists(syncRootPath) && Directory.EnumerateFileSystemEntries(syncRootPath).Any()) return true;
            return LeftoverDirs(syncRootPath).Count > 0;
        }
        catch { return true; }
    }
}
