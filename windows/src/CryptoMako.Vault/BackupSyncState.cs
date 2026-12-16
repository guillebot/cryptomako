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
            return JsonSerializer.Deserialize<BackupSyncState>(File.ReadAllText(path), VaultSettings.JsonOptions)
                ?? new BackupSyncState();
        }
        catch
        {
            return new BackupSyncState();
        }
    }

    public void SaveToFile(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, VaultSettings.JsonOptions));
        }
        catch
        {
            // Best-effort; never fail a sync because the index could not persist.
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
        BackupSyncState copy;
        lock (gate)
        {
            copy = new BackupSyncState { Files = new Dictionary<string, BackupFileFingerprint>(Files, StringComparer.Ordinal) };
        }
        copy.SaveToFile(path);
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
