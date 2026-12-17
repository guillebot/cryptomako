namespace CryptoMako.Vault;

public sealed partial class VaultSession
{
    /// <summary>
    /// Opens a random-access reader over a vault file (WinFsp Phase 1). Only the chunks covering each
    /// read are fetched (Range GET on S3) and decrypted; nothing is written to disk.
    /// </summary>
    public Task<IVaultFileReader> OpenReaderAsync(string cleartextPath, CancellationToken ct = default)
        => OpenReaderAsync(cleartextPath, VaultFileReader.DefaultCacheBytes, VaultFileReader.DefaultReadAheadChunks, ct);

    internal async Task<IVaultFileReader> OpenReaderAsync(string cleartextPath, int cacheBytes, int readAheadChunks, CancellationToken ct = default)
    {
        var node = await ResolveAsync(cleartextPath, ct).ConfigureAwait(false);
        if (node.Kind != NodeKind.File)
            throw new InvalidOperationException($"not a file: {cleartextPath}");
        var worker = MakeWorkerCryptor();
        try
        {
            return await VaultFileReader.OpenAsync(_store, node.CiphertextKey, worker, cacheBytes, readAheadChunks, ct).ConfigureAwait(false);
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }
}
