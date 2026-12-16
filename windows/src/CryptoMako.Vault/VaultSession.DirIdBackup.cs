using System.Text;

namespace CryptoMako.Vault;

public sealed partial class VaultSession
{
    /// <summary>dirid.c9r forms found on disk.</summary>
    public enum DirIdBackupForm { Empty, Plaintext, Encrypted }

    public sealed record DirIdBackupResult(string DirId, DirIdBackupForm Form);

    /// <summary>
    /// Reads a dirid.c9r (directory id backup) in any of the forms found in the wild:
    /// encrypted content (Cryptomator, written with the same call as the root backup),
    /// a plaintext dir id (older CryptoMako builds), or empty (root). Recovery only:
    /// normal listing reads the dir id from the parent's dir.c9r and never needs dirid.c9r.
    /// Returns null when the bytes are none of these forms.
    /// </summary>
    public DirIdBackupResult? DecodeDirIdBackup(byte[] bytes)
    {
        if (bytes.Length == 0)
            return new DirIdBackupResult("", DirIdBackupForm.Empty);
        var text = Encoding.UTF8.GetString(bytes).Trim();
        if (IsDirIdText(text))
            return new DirIdBackupResult(text, DirIdBackupForm.Plaintext);
        if (bytes.Length < Cryptor.FileHeaderSize)
            return null;
        try
        {
            byte[] clear;
            using (var worker = MakeWorkerCryptor())
                clear = worker.DecryptContent(bytes);
            if (clear.Length == 0)
                return new DirIdBackupResult("", DirIdBackupForm.Encrypted);
            var id = Encoding.UTF8.GetString(clear).Trim();
            return IsDirIdText(id) ? new DirIdBackupResult(id, DirIdBackupForm.Encrypted) : null;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Reads and decodes the dirid.c9r under a ciphertext content directory prefix (e.g. "d/XX/YYY.../"). Null if missing or unreadable.</summary>
    public async Task<DirIdBackupResult?> ReadDirIdBackupAsync(string contentDirPrefix, CancellationToken ct = default)
    {
        byte[] bytes;
        try { bytes = await _store.GetObjectAsync(contentDirPrefix + "dirid.c9r", ct).ConfigureAwait(false); }
        catch (ObjectNotFoundException) { return null; }
        return DecodeDirIdBackup(bytes);
    }

    private static bool IsDirIdText(string s) =>
        s.Length is > 0 and <= 36 && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>Encrypts a directory id for dirid.c9r, the same way the root backup (encrypted empty) is written.</summary>
    private byte[] EncryptDirIdBackup(string dirId)
    {
        using var worker = MakeWorkerCryptor();
        return worker.EncryptContent(Encoding.UTF8.GetBytes(dirId));
    }
}
