using System.Linq;
using System.Text.Json;


namespace CryptoMako.Vault;

public sealed class BackupFileFingerprint
{
    public long Size { get; set; }
    public long ContentModificationUtcTicks { get; set; }

    public bool Matches(long size, DateTimeOffset mtimeUtc) =>
        Size == size && Math.Abs(ContentModificationUtcTicks - mtimeUtc.UtcTicks) < TimeSpan.TicksPerMillisecond;
}

/// <summary>Local index of successfully synced files (mtime + size). Best-effort persistence.</summary>
public sealed class BackupSyncState
{
    public Dictionary<string, BackupFileFingerprint> Files { get; set; } = new(StringComparer.Ordinal);

    public static string Key(string vaultFolder, string relativePath) => $"{vaultFolder}/{relativePath}";

    public static BackupSyncState LoadFromFile(string path)
    {
        if (!File.Exists(path)) return new BackupSyncState();
        try
        {
            // Streamed parse: the file is never held as one big string (a 140 MB index became a
            // ~280 MB UTF-16 string before). Duplicate keys, if any, collapse to one entry.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024);
            return ReadFrom(fs);
        }
        catch
        {
            return new BackupSyncState();
        }
    }

    /// <summary>
    /// Reads the index JSON ({ "Files": { key: { "Size": n, "ContentModificationUtcTicks": n } } })
    /// token by token with Utf8JsonReader over a small buffer: no document tree, no whole-file string.
    /// </summary>
    public static BackupSyncState ReadFrom(Stream stream)
    {
        var state = new BackupSyncState();
        var buffer = new byte[128 * 1024];
        var stateJson = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

        // Parser position: 0 = root object, 1 = inside root, 2 = inside Files, 3 = inside one entry.
        var depth = 0;
        var inFiles = false;
        var entryDepth = -1;
        string? currentKey = null;
        var fp = new BackupFileFingerprint();
        string? propName = null;
        var filesDepth = -1;

        var filled = 0;
        var isFinal = false;
        while (true)
        {
            if (!isFinal)
            {
                var n = stream.Read(buffer, filled, buffer.Length - filled);
                filled += n;
                if (n == 0) isFinal = true;
            }
            var reader = new Utf8JsonReader(buffer.AsSpan(0, filled), isFinal, stateJson);
            var consumed = 0;
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        depth++;
                        if (depth == 2 && string.Equals(propName, "Files", StringComparison.OrdinalIgnoreCase) && !inFiles)
                        {
                            inFiles = true;
                            filesDepth = depth;
                        }
                        else if (inFiles && depth == filesDepth + 1)
                        {
                            entryDepth = depth;
                            fp = new BackupFileFingerprint();
                        }
                        break;
                    case JsonTokenType.EndObject:
                        if (inFiles && depth == entryDepth && currentKey is not null)
                        {
                            state.Files[currentKey] = fp;
                            currentKey = null;
                            entryDepth = -1;
                        }
                        else if (inFiles && depth == filesDepth)
                        {
                            inFiles = false;
                        }
                        depth--;
                        break;
                    case JsonTokenType.PropertyName:
                        var name = reader.GetString() ?? "";
                        if (inFiles && depth == filesDepth)
                            currentKey = name;
                        propName = name;
                        break;
                    case JsonTokenType.Number:
                        if (inFiles && depth == entryDepth)
                        {
                            if (string.Equals(propName, "Size", StringComparison.OrdinalIgnoreCase)) fp.Size = reader.GetInt64();
                            else if (string.Equals(propName, "ContentModificationUtcTicks", StringComparison.OrdinalIgnoreCase)) fp.ContentModificationUtcTicks = reader.GetInt64();
                        }
                        break;
                }
                consumed = (int)reader.BytesConsumed;
            }
            stateJson = reader.CurrentState;
            var left = filled - consumed;
            if (left > 0) Buffer.BlockCopy(buffer, consumed, buffer, 0, left);
            filled = left;
            if (isFinal) break;
            if (filled == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2); // only for a single token larger than the buffer
        }
        return state;
    }
    public void SaveToFile(string path)
    {
        try
        {
            WriteStreamed(path, Files);
        }
        catch
        {
            // Best-effort; never fail a sync because the index could not persist.
        }
    }

    private static readonly JsonWriterOptions IndexWriterOptions = new() { Indented = true };

    /// <summary>
    /// Streams the index to a temp file next to <paramref name="path"/> and moves it into place, so a
    /// crash mid-write never leaves a truncated index. No full copy of the dictionary and no single
    /// giant JSON string: entries are written one by one.
    /// </summary>
    private static void WriteStreamed(string path, IEnumerable<KeyValuePair<string, BackupFileFingerprint>> entries)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024))
            using (var w = new Utf8JsonWriter(fs, IndexWriterOptions))
            {
                w.WriteStartObject();
                w.WriteStartObject("Files");
                foreach (var (key, fp) in entries)
                {
                    w.WriteStartObject(key);
                    w.WriteNumber("Size", fp.Size);
                    w.WriteNumber("ContentModificationUtcTicks", fp.ContentModificationUtcTicks);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
    /// <summary>
    /// Drop fingerprint keys under a relative path after Sync-mode vault orphan delete.
    /// </summary>
    public void RemoveUnder(string vaultFolder, string relativePath, bool isDirectory)
    {
        var baseKey = Key(vaultFolder, relativePath);
        if (!isDirectory)
        {
            Files.Remove(baseKey);
            return;
        }
        var prefix = baseKey + "/";
        var victims = Files.Keys.Where(k => k == baseKey || k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var k in victims)
            Files.Remove(k);
    }

    /// <summary>
    /// Saves a consistent copy of the index. The copy is taken under <paramref name="gate"/>
    /// (the engine's state lock), so worker threads may keep adding fingerprints while the JSON
    /// is written. Best-effort like <see cref="SaveToFile"/>.
    /// </summary>
    public void SaveSnapshotToFile(string path, object gate)
    {
        try
        {
            // Written under the engine's state lock straight from the live dictionary, streamed:
            // no second dictionary and no snapshot array, so a save costs only the write buffers.
            lock (gate)
            {
                WriteStreamed(path, Files);
            }
        }
        catch
        {
            // Best-effort; never fail a sync because the index could not persist.
        }
    }
}

/// <summary>
/// When the backup index is written during a run (macOS BackupStatePersistPolicy: every 512
/// committed puts or every 30 s, whichever comes first), so a restart or kill resumes instead of
/// re-uploading everything since the last completed run.
/// </summary>
public static class BackupStatePersistPolicy
{
    public const int PutThreshold = 512;
    public static readonly TimeSpan TimeThreshold = TimeSpan.FromSeconds(30);

    public static bool ShouldPersist(int putsSinceSave, TimeSpan elapsed) =>
        putsSinceSave > 0 && (putsSinceSave >= PutThreshold || elapsed >= TimeThreshold);
}
