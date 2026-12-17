using System.Text.Json;

namespace CryptoMako.WinFsp;

/// <summary>
/// Picks a drive letter per vault: the remembered letter when it is still free, otherwise the first free
/// letter from Z down to D. Remembered letters live in <c>%LOCALAPPDATA%\CryptoMako\mounts.json</c>
/// (Windows-local only; <c>vaults.json</c> is never touched, so macOS compatibility stays intact).
/// </summary>
public sealed class DriveLetterAllocator
{
    public const string FileName = "mounts.json";
    private readonly Func<ISet<char>> _usedLetters;
    private readonly string _mountsPath;
    private readonly object _lock = new();

    public DriveLetterAllocator(string mountsPath, Func<ISet<char>>? usedLetters = null)
    {
        _mountsPath = mountsPath;
        _usedLetters = usedLetters ?? GetUsedDriveLetters;
    }

    /// <summary>Allocator using the default local data folder (honors test isolation overrides).</summary>
    public static DriveLetterAllocator CreateDefault() => new(DefaultMountsPath());

    public string MountsPath => _mountsPath;

    /// <summary>
    /// %LOCALAPPDATA%\CryptoMako\mounts.json. The CRYPTOMAKO_LOCALAPPDATA_DIR override is honored only in a
    /// test host with CRYPTOMAKO_TEST_ISOLATION=1 (same rule as AppPaths).
    /// </summary>
    public static string DefaultMountsPath()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (Environment.GetEnvironmentVariable("CRYPTOMAKO_TEST_ISOLATION") == "1" && IsTestHost())
        {
            var o = Environment.GetEnvironmentVariable("CRYPTOMAKO_LOCALAPPDATA_DIR");
            if (!string.IsNullOrWhiteSpace(o)) local = o;
        }
        var trimmed = local.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dir = string.Equals(Path.GetFileName(trimmed), "CryptoMako", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : Path.Combine(trimmed, "CryptoMako");
        return Path.Combine(dir, FileName);
    }

    private static bool IsTestHost()
    {
        var name = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
        if (name.Contains("testhost", StringComparison.OrdinalIgnoreCase) || name.Contains("xunit", StringComparison.OrdinalIgnoreCase))
            return true;
        var entry = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "";
        return entry.Contains("testhost", StringComparison.OrdinalIgnoreCase) || entry.Contains("xunit", StringComparison.OrdinalIgnoreCase);
    }

    public static ISet<char> GetUsedDriveLetters()
    {
        var used = new HashSet<char>();
        foreach (var d in DriveInfo.GetDrives())
        {
            var n = d.Name;
            if (n.Length > 0 && char.IsLetter(n[0])) used.Add(char.ToUpperInvariant(n[0]));
        }
        // Letters that exist as DOS devices but are not reported by DriveInfo (e.g. subst) .
        try
        {
            foreach (var l in Environment.GetLogicalDrives())
                if (l.Length > 0 && char.IsLetter(l[0])) used.Add(char.ToUpperInvariant(l[0]));
        }
        catch { /* ignore */ }
        return used;
    }

    /// <summary>Remembered letter for a vault ("Z:"), or null.</summary>
    public string? RememberedLetter(string vaultId)
    {
        lock (_lock)
        {
            var map = Load();
            return map.TryGetValue(vaultId, out var l) ? l : null;
        }
    }

    /// <summary>
    /// Allocates a mount point ("Z:") for <paramref name="vaultId"/>. Uses the remembered letter when free,
    /// else the first free letter from Z down to D. Letters in <paramref name="reserved"/> (letters used by
    /// other mounted vaults) are treated as used. Persists the choice.
    /// </summary>
    public string Allocate(string vaultId, IEnumerable<string>? reserved = null)
    {
        if (string.IsNullOrWhiteSpace(vaultId)) throw new ArgumentException("vault id required", nameof(vaultId));
        lock (_lock)
        {
            var used = new HashSet<char>(_usedLetters().Select(char.ToUpperInvariant));
            if (reserved is not null)
                foreach (var r in reserved)
                    if (!string.IsNullOrEmpty(r) && char.IsLetter(r[0])) used.Add(char.ToUpperInvariant(r[0]));

            var map = Load();
            char? chosen = null;
            if (map.TryGetValue(vaultId, out var remembered) && remembered.Length > 0)
            {
                var c = char.ToUpperInvariant(remembered[0]);
                if (c is >= 'D' and <= 'Z' && !used.Contains(c)) chosen = c;
            }
            if (chosen is null)
            {
                for (var c = 'Z'; c >= 'D'; c--)
                {
                    if (!used.Contains(c)) { chosen = c; break; }
                }
            }
            if (chosen is null)
                throw new IOException("No free drive letter (D: to Z:) is available to mount the vault.");

            var letter = chosen.Value + ":";
            map[vaultId] = letter;
            Save(map);
            return letter;
        }
    }

    /// <summary>Forgets a vault's remembered letter (e.g. when the vault is removed from this PC).</summary>
    public void Forget(string vaultId)
    {
        lock (_lock)
        {
            var map = Load();
            if (map.Remove(vaultId)) Save(map);
        }
    }

    private Dictionary<string, string> Load()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(_mountsPath)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(_mountsPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            if (!doc.RootElement.TryGetProperty("vaults", out var vaults) || vaults.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in vaults.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                var v = p.Value.GetString() ?? "";
                if (v.Length >= 1 && char.IsLetter(v[0]))
                    map[p.Name] = char.ToUpperInvariant(v[0]) + ":";
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Corrupt or unreadable mounts.json: start fresh; letters are only a convenience.
        }
        return map;
    }

    private void Save(Dictionary<string, string> map)
    {
        var dir = Path.GetDirectoryName(_mountsPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var payload = new { version = 1, vaults = map.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(kv => kv.Key, kv => kv.Value) };
        var tmp = _mountsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _mountsPath, overwrite: true);
    }
}
