using System.Security.Cryptography;
using System.Text;

namespace CryptoMako.Vault;

/// <summary>
/// Creates a new, standard Cryptomator vault (format 8, SIV_GCM) in an empty bucket/prefix or
/// folder: masterkey.cryptomator (scrypt N=2^15, r=8), a signed vault.cryptomator and the root
/// directory d/XX/YYYY…/dirid.c9r. Port of the macOS VaultCreator (1.2.0 + 1.2.2 write check).
/// Never overwrites: it refuses when any vault file or anything under d/ already exists, and checks
/// each key again right before writing it. The only object it ever deletes is its own write-check file.
/// </summary>
public static class VaultCreator
{
    public const int ScryptCostParam = 1 << 15;
    public const int MinimumPasswordLength = 8;
    /// <summary>Name prefix of the write check's temporary object (a fresh GUID follows).</summary>
    public const string WriteCheckPrefix = ".cryptomako-write-check-";

    public enum ProbeResult { Empty, ExistingVault, PartialVault }

    public sealed class CreateException : Exception
    {
        public enum Kind { NotEmpty, WeakPassword, VerifyFailed, NotWritable, NotDeletable }
        public Kind Reason { get; }
        public string? Leftover { get; }
        public CreateException(Kind reason, string message, string? leftover = null, Exception? inner = null)
            : base(message, inner)
        {
            Reason = reason;
            Leftover = leftover;
        }
    }

    /// <summary>What is at the prefix right now, plus the vault files found.</summary>
    public static async Task<(ProbeResult Result, IReadOnlyList<string> Found)> ProbeAsync(
        IObjectStore store, string prefix, CancellationToken ct = default)
    {
        var found = await ExistingVaultKeysAsync(store, VaultSession.NormalizePrefix(prefix), ct).ConfigureAwait(false);
        if (found.Contains("vault.cryptomator")) return (ProbeResult.ExistingVault, found);
        return (found.Count == 0 ? ProbeResult.Empty : ProbeResult.PartialVault, found);
    }

    internal static async Task<List<string>> ExistingVaultKeysAsync(IObjectStore store, string vaultPrefix, CancellationToken ct)
    {
        var found = new List<string>();
        foreach (var name in new[] { "vault.cryptomator", "masterkey.cryptomator" })
            if (await ExistsAsync(store, vaultPrefix + name, ct).ConfigureAwait(false))
                found.Add(name);
        var d = await store.ListImmediateAsync(vaultPrefix + "d/", ct).ConfigureAwait(false);
        if (d.Objects.Count > 0 || d.CommonPrefixes.Count > 0) found.Add("d/");
        return found;
    }

    private static async Task<bool> ExistsAsync(IObjectStore store, string key, CancellationToken ct)
    {
        try
        {
            await store.HeadObjectAsync(key, ct).ConfigureAwait(false);
            return true;
        }
        catch (ObjectNotFoundException) { return false; }
        catch (FileNotFoundException) { return false; }
    }

    /// <summary>
    /// Cheap preflight before any vault file is written: put a tiny, uniquely named object under the
    /// prefix and delete it again. Run only after the prefix was found free of vault files.
    /// </summary>
    public static async Task CheckWriteAccessAsync(IObjectStore store, string prefix, string? bucket, CancellationToken ct = default)
    {
        var vaultPrefix = VaultSession.NormalizePrefix(prefix);
        var name = WriteCheckPrefix + Guid.NewGuid().ToString("D").ToLowerInvariant();
        var key = vaultPrefix + name;
        if (await ExistsAsync(store, key, ct).ConfigureAwait(false))
            throw new CreateException(CreateException.Kind.NotEmpty, NotEmptyMessage([name]));
        try
        {
            await store.PutObjectAsync(key, Encoding.UTF8.GetBytes("CryptoMako write check; safe to delete.\n"), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CreateException(CreateException.Kind.NotWritable,
                S3ErrorExplainer.HumanReadable(ex, bucket) + " Nothing was created.", inner: ex);
        }
        try
        {
            await store.DeleteObjectAsync(key, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CreateException(CreateException.Kind.NotDeletable,
                S3ErrorExplainer.HumanReadable(ex, bucket)
                + $" No vault was created. A small test file ({key}) was left in the bucket; delete it once the key has delete rights, or leave it, it does no harm.",
                leftover: key, inner: ex);
        }
    }

    /// <summary>null = acceptable. Not a strength meter, just the hard floor.</summary>
    public static string? PasswordProblem(string password, string confirm)
    {
        if ((password ?? "").EnumerateRunes().Count() < MinimumPasswordLength)
            return $"Use at least {MinimumPasswordLength} characters.";
        if (password != confirm) return "The passwords don't match.";
        return null;
    }

    private static string NotEmptyMessage(IEnumerable<string> keys) =>
        $"Vault files already exist at this location ({string.Join(", ", keys)}). Nothing was changed.";

    /// <summary>Creates the vault and proves it opens with the normal unlock path. Returns the unlocked session.</summary>
    public static async Task<VaultSession> CreateAsync(
        IObjectStore store, string prefix, string passphrase, string? bucket = null, string? rootLabel = null,
        int scryptCostParam = ScryptCostParam, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new CreateException(CreateException.Kind.WeakPassword, "Enter a password.");
        var vaultPrefix = VaultSession.NormalizePrefix(prefix);
        var existing = await ExistingVaultKeysAsync(store, vaultPrefix, ct).ConfigureAwait(false);
        if (existing.Count > 0)
            throw new CreateException(CreateException.Kind.NotEmpty, NotEmptyMessage(existing));
        await CheckWriteAccessAsync(store, vaultPrefix, bucket, ct).ConfigureAwait(false);

        using var masterkey = new Masterkey(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var masterJson = MasterkeyFile.CreateJson(masterkey, passphrase, scryptCostParam);
        var parsed = MasterkeyFile.Parse(masterJson);
        MasterkeyFile.CheckScryptParams(parsed.ScryptCostParam, parsed.ScryptBlockSize);

        string token;
        var raw = masterkey.RawKey;
        try
        {
            token = VaultJwt.Sign(new VaultJwt.Payload
            {
                Format = 8,
                CipherCombo = "SIV_GCM",
                ShorteningThreshold = 220,
                Jti = Guid.NewGuid().ToString("D").ToLowerInvariant(),
            }, raw);
        }
        finally { CryptographicOperations.ZeroMemory(raw); }

        // Root directory marker: stock Cryptomator writes the dir-ID backup encrypted; the root id
        // is empty, so it is an encrypted empty file.
        string rootPrefix;
        byte[] dirid;
        using (var cryptor = new Cryptor(masterkey.Clone(), ownsMasterkey: true))
        {
            rootPrefix = DirLayout.CiphertextDirectoryPrefix(vaultPrefix, cryptor, "");
            dirid = cryptor.EncryptContent(ReadOnlySpan<byte>.Empty);
        }

        // masterkey first: a crash after it leaves a partial vault that Probe reports (and Create
        // refuses), never a vault.cryptomator without a key.
        foreach (var (key, data) in new[]
                 {
                     (vaultPrefix + "masterkey.cryptomator", Encoding.UTF8.GetBytes(masterJson)),
                     (vaultPrefix + "vault.cryptomator", Encoding.UTF8.GetBytes(token)),
                     (rootPrefix + "dirid.c9r", dirid),
                 })
        {
            if (await ExistsAsync(store, key, ct).ConfigureAwait(false))
                throw new CreateException(CreateException.Kind.NotEmpty, NotEmptyMessage([key]));
            await store.PutObjectAsync(key, data, ct).ConfigureAwait(false);
        }

        try
        {
            return await VaultSession.UnlockAsync(store, vaultPrefix, passphrase, rootLabel, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CreateException(CreateException.Kind.VerifyFailed,
                $"The new vault was written but could not be opened again ({ex.Message}). Nothing was deleted.", inner: ex);
        }
    }
}

/// <summary>
/// Back Up Vault Key (macOS 1.1.0 parity): copy masterkey.cryptomator + vault.cryptomator byte for byte
/// (never decrypted) into a new CryptoMako-&lt;vault&gt;-key-backup-&lt;date&gt; folder. Never overwrites
/// (adds " 2", " 3"), verifies by reading back, leaves nothing behind on failure. Works while locked.
/// </summary>
public static class VaultKeyBackup
{
    public static readonly string[] FileNames = ["masterkey.cryptomator", "vault.cryptomator"];

    public static async Task<string> BackUpAsync(IObjectStore store, string prefix, string vaultName, string destinationParent,
        DateTimeOffset? now = null, CancellationToken ct = default)
    {
        var vaultPrefix = VaultSession.NormalizePrefix(prefix);
        var files = new List<(string Name, byte[] Data)>();
        foreach (var name in FileNames)
        {
            byte[] data;
            try { data = await store.GetObjectAsync(vaultPrefix + name, ct).ConfigureAwait(false); }
            catch (ObjectNotFoundException) { throw new FileNotFoundException($"{name} is missing from the vault. Nothing was saved."); }
            if (data.Length == 0) throw new InvalidDataException($"{name} in the vault is empty. Nothing was saved.");
            files.Add((name, data));
        }

        var safeName = new string((vaultName ?? "vault").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray()).Trim();
        if (safeName.Length == 0) safeName = "vault";
        var stamp = (now ?? DateTimeOffset.Now).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var baseName = $"CryptoMako-{safeName}-key-backup-{stamp}";
        Directory.CreateDirectory(destinationParent);
        var folder = Path.Combine(destinationParent, baseName);
        for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++)
            folder = Path.Combine(destinationParent, $"{baseName} {n}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var (name, data) in files)
            {
                var path = Path.Combine(folder, name);
                using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await fs.WriteAsync(data, ct).ConfigureAwait(false);
                var back = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                if (!back.AsSpan().SequenceEqual(data))
                    throw new IOException($"{name} did not read back identically.");
            }
        }
        catch
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
            throw;
        }
        return folder;
    }
}
