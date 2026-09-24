from pathlib import Path

# 1) ExplorerViewerController: recursive false
p = Path("windows/src/CryptoMako.Desktop/ExplorerViewerController.cs")
t = p.read_text(encoding="utf-8")
old = "var n = await _provider.PopulateRootPlaceholdersAsync(recursive: true, ct: ct)"
new = "var n = await _provider.PopulateRootPlaceholdersAsync(recursive: false, ct: ct)"
if old not in t:
    raise SystemExit("recursive true not found")
t = t.replace(old, new, 1)
# Add clarifying log comment nearby
t = t.replace(
    "var n = await _provider.PopulateRootPlaceholdersAsync(recursive: false, ct: ct)\n                    .ConfigureAwait(false);\n                _vm.LogLine($\"CfAPI placeholders seeded: {n} under {AppPaths.SyncRootPath}\");",
    " // Root level only — nested dirs seed on FETCH_PLACEHOLDERS (avoids full-tree S3 walk + serial CfCreate).\n                var n = await _provider.PopulateRootPlaceholdersAsync(recursive: false, ct: ct)\n                    .ConfigureAwait(false);\n                _vm.LogLine($\"CfAPI placeholders seeded (root-only): {n} under {AppPaths.SyncRootPath}\");",
    1,
)
p.write_text(t, encoding="utf-8", newline="\r\n")
print("OK ExplorerViewerController")

# 2) CreatePlaceholders: batch siblings by parent
cf = Path("windows/src/CryptoMako.CfApi/CloudFilesProvider.cs")
c = cf.read_text(encoding="utf-8")

old_create = '''    public int CreatePlaceholders(IReadOnlyList<CloudFilesPlaceholder> placeholders)
    {
        EnsureWindows();
        if (!_registered)
            throw new InvalidOperationException("RegisterSyncRoot first.");
        if (placeholders.Count == 0) return 0;

        // Create by depth so parent dir placeholders exist before children.
        var ordered = placeholders
            .OrderBy(p => p.CleartextRelativePath.Count(c => c is '/' or '\\\\'))
            .ThenBy(p => p.IsDirectory ? 0 : 1)
            .ThenBy(p => p.CleartextRelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var total = 0;
        foreach (var depthGroup in ordered.GroupBy(p => p.CleartextRelativePath.Count(c => c is '/' or '\\\\')))
        {
            foreach (var item in depthGroup)
            {
                try
                {
                    total += CreatePlaceholderBatch(new[] { item });
                }
                catch (Exception ex)
                {
                    // Skip invalid names / oversized paths rather than aborting the whole populate.
                    System.Diagnostics.Debug.WriteLine(
                        "CreatePlaceholder skipped " + item.CleartextRelativePath + ": " + ex.Message);
                }
            }
        }
        return total;
    }

    private int CreatePlaceholderBatch(IReadOnlyList<CloudFilesPlaceholder> placeholders)
    {
        // One item at a time from CreatePlaceholders; BaseDirectoryPath = parent folder.
        if (placeholders.Count != 1)
            throw new ArgumentException("CreatePlaceholderBatch expects a single item.");

        var p = placeholders[0];
        var rel = p.CleartextRelativePath.Replace('\\\\', '/').TrimStart('/');
        var slash = rel.LastIndexOf('/');
        var parentRel = slash >= 0 ? rel[..slash] : "";
        var leaf = slash >= 0 ? rel[(slash + 1)..] : rel;
        var baseDir = string.IsNullOrEmpty(parentRel)
            ? SyncRootPath
            : Path.Combine(SyncRootPath, parentRel.Replace('/', Path.DirectorySeparatorChar));

        var pins = new List<IntPtr>();
        try
        {
            var identityBytes = Encoding.UTF8.GetBytes("/" + rel);
            var idPtr = Marshal.AllocHGlobal(identityBytes.Length);
            pins.Add(idPtr);
            Marshal.Copy(identityBytes, 0, idPtr, identityBytes.Length);

            var basic = new FILE_BASIC_INFO
            {
                FileAttributes = p.IsDirectory
                    ? FileFlagsAndAttributes.FILE_ATTRIBUTE_DIRECTORY
                    : FileFlagsAndAttributes.FILE_ATTRIBUTE_NORMAL,
            };

            var infos = new[]
            {
                new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = leaf.Replace('/', '\\\\'),
                    FsMetadata = new CF_FS_METADATA
                    {
                        BasicInfo = basic,
                        FileSize = p.IsDirectory ? 0 : (p.FileSize ?? 0),
                    },
                    FileIdentity = idPtr,
                    FileIdentityLength = (uint)identityBytes.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                },
            };

            CfCreatePlaceholders(
                baseDir,
                infos,
                1,
                CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE,
                out var processed).ThrowIfFailed();
            return (int)processed;
        }
        finally
        {
            foreach (var ptr in pins)
                Marshal.FreeHGlobal(ptr);
        }
    }
'''

# The file may use single backslashes in char literals - read actual content
start = c.find("    public int CreatePlaceholders(")
end = c.find("    /// <summary>\n    /// Seeds placeholders under the sync root.")
if start < 0 or end < 0:
    raise SystemExit(f"markers {start} {end}")

new_create = r'''    public int CreatePlaceholders(IReadOnlyList<CloudFilesPlaceholder> placeholders)
    {
        EnsureWindows();
        if (!_registered)
            throw new InvalidOperationException("RegisterSyncRoot first.");
        if (placeholders.Count == 0) return 0;

        // Create by depth so parent dir placeholders exist before children.
        // Within a depth, batch siblings that share the same parent into one CfCreatePlaceholders
        // call (Explorer FETCH used to seed N children with N serial kernel round-trips).
        var ordered = placeholders
            .OrderBy(p => p.CleartextRelativePath.Count(ch => ch is '/' or '\\'))
            .ThenBy(p => p.IsDirectory ? 0 : 1)
            .ThenBy(p => p.CleartextRelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var total = 0;
        foreach (var depthGroup in ordered.GroupBy(p => p.CleartextRelativePath.Count(ch => ch is '/' or '\\')))
        {
            foreach (var parentGroup in depthGroup.GroupBy(ParentRelativeOf, StringComparer.OrdinalIgnoreCase))
            {
                var batch = parentGroup.ToList();
                try
                {
                    total += CreatePlaceholderBatch(batch);
                }
                catch (Exception ex)
                {
                    // Fall back one-by-one so one bad name does not abort the sibling batch.
                    System.Diagnostics.Debug.WriteLine(
                        "CreatePlaceholder batch soft-fail (" + batch.Count + "): " + ex.Message);
                    foreach (var item in batch)
                    {
                        try { total += CreatePlaceholderBatch(new[] { item }); }
                        catch (Exception ex2)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                "CreatePlaceholder skipped " + item.CleartextRelativePath + ": " + ex2.Message);
                        }
                    }
                }
            }
        }
        return total;
    }

    private static string ParentRelativeOf(CloudFilesPlaceholder p)
    {
        var rel = p.CleartextRelativePath.Replace('\\', '/').TrimStart('/');
        var slash = rel.LastIndexOf('/');
        return slash >= 0 ? rel[..slash] : "";
    }

    private int CreatePlaceholderBatch(IReadOnlyList<CloudFilesPlaceholder> placeholders)
    {
        if (placeholders.Count == 0) return 0;

        var parentRel = ParentRelativeOf(placeholders[0]);
        var baseDir = string.IsNullOrEmpty(parentRel)
            ? SyncRootPath
            : Path.Combine(SyncRootPath, parentRel.Replace('/', Path.DirectorySeparatorChar));

        var pins = new List<IntPtr>();
        try
        {
            var infos = new CF_PLACEHOLDER_CREATE_INFO[placeholders.Count];
            for (var i = 0; i < placeholders.Count; i++)
            {
                var p = placeholders[i];
                var rel = p.CleartextRelativePath.Replace('\\', '/').TrimStart('/');
                if (!string.Equals(ParentRelativeOf(p), parentRel, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("CreatePlaceholderBatch requires a single parent directory.");
                var slash = rel.LastIndexOf('/');
                var leaf = slash >= 0 ? rel[(slash + 1)..] : rel;

                var identityBytes = Encoding.UTF8.GetBytes("/" + rel);
                var idPtr = Marshal.AllocHGlobal(identityBytes.Length);
                pins.Add(idPtr);
                Marshal.Copy(identityBytes, 0, idPtr, identityBytes.Length);

                var basic = new FILE_BASIC_INFO
                {
                    FileAttributes = p.IsDirectory
                        ? FileFlagsAndAttributes.FILE_ATTRIBUTE_DIRECTORY
                        : FileFlagsAndAttributes.FILE_ATTRIBUTE_NORMAL,
                };

                infos[i] = new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = leaf.Replace('/', '\\'),
                    FsMetadata = new CF_FS_METADATA
                    {
                        BasicInfo = basic,
                        FileSize = p.IsDirectory ? 0 : (p.FileSize ?? 0),
                    },
                    FileIdentity = idPtr,
                    FileIdentityLength = (uint)identityBytes.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                };
            }

            CfCreatePlaceholders(
                baseDir,
                infos,
                (uint)infos.Length,
                CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE,
                out var processed).ThrowIfFailed();
            return (int)processed;
        }
        finally
        {
            foreach (var ptr in pins)
                Marshal.FreeHGlobal(ptr);
        }
    }

'''

c = c[:start] + new_create + c[end:]
cf.write_text(c, encoding="utf-8", newline="\n")
print("OK CloudFilesProvider CreatePlaceholders batch")
