using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Dorssel.Security.Cryptography;

namespace CryptoMako.Vault;

/// <summary>Cryptomator format-8 cryptor (SIV filenames + SIV_GCM content).</summary>
public sealed class Cryptor : IDisposable
{
    public const int NonceLen = 12;
    public const int TagLen = 16;
    public const int CleartextChunkSize = 32 * 1024;
    private const int FileHeaderLegacyPayloadSize = 8;
    private const int FileHeaderPayloadSize = FileHeaderLegacyPayloadSize + 32;
    public const int FileHeaderSize = NonceLen + FileHeaderPayloadSize + TagLen;

    private readonly Masterkey _masterkey;
    // AesSiv (and the AesCmac inside it) keeps per-operation state, so one instance must not be
    // used by two threads at once. Backup Sync uploads and CfAPI callbacks run in parallel on the
    // same session. Each thread gets its own AesSiv, created on first use.
    private readonly ThreadLocal<AesSiv> _siv;
    private readonly List<AesSiv> _sivInstances = new();
    private readonly object _sivInstancesLock = new();
    private volatile bool _disposed;
    private readonly bool _ownsMasterkey;

    public Cryptor(Masterkey masterkey, bool ownsMasterkey = false)
    {
        _masterkey = masterkey;
        _ownsMasterkey = ownsMasterkey;
        // SivKey allocates aes||mac copy ? zero after AesSiv takes its own key material.
        _siv = new ThreadLocal<AesSiv>(() =>
        {
            var sivKey = _masterkey.SivKey;
            try
            {
                var siv = new AesSiv(sivKey);
                lock (_sivInstancesLock)
                {
                    if (_disposed) { siv.Dispose(); throw new ObjectDisposedException(nameof(Cryptor)); }
                    _sivInstances.Add(siv);
                }
                return siv;
            }
            finally { CryptographicOperations.ZeroMemory(sivKey); }
        });
    }

    public static Cryptor CreateWorker(Masterkey shared) =>
        new(shared.Clone(), ownsMasterkey: true);

    public string EncryptDirId(ReadOnlySpan<byte> dirId)
    {
        var ciphertext = new byte[dirId.Length + 16];
        Siv.Encrypt(dirId.ToArray(), ciphertext);
        return Base32Rfc4648.Encode(SHA1.HashData(ciphertext));
    }

    public string EncryptFileName(string cleartextName, ReadOnlySpan<byte> dirId)
    {
        VaultName.Validate(cleartextName);
        var normalized = cleartextName.Normalize(NormalizationForm.FormC);
        VaultName.Validate(normalized);
        var clear = Encoding.UTF8.GetBytes(normalized);
        var ciphertext = new byte[clear.Length + 16];
        Siv.Encrypt(clear, ciphertext, dirId.ToArray());
        return EncodingUtil.ToBase64UrlPadded(ciphertext);
    }

    public string DecryptFileName(string ciphertextName, ReadOnlySpan<byte> dirId)
    {
        var ciphertext = EncodingUtil.Base64Url(ciphertextName);
        if (ciphertext.Length < 16)
            throw new CryptographicException("ciphertext name too short");
        var plaintext = new byte[ciphertext.Length - 16];
        Siv.Decrypt(ciphertext, plaintext, dirId.ToArray());
        var name = Encoding.UTF8.GetString(plaintext);
        // Authentic is not safe: refuse "..", separators and control characters.
        VaultName.Validate(name);
        return name;
    }

    public byte[] EncryptContent(ReadOnlySpan<byte> cleartext)
    {
        var headerNonce = RandomNumberGenerator.GetBytes(NonceLen);
        var fileKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var headerClear = new byte[FileHeaderPayloadSize];
            headerClear.AsSpan(0, FileHeaderLegacyPayloadSize).Fill(0xFF);
            fileKey.CopyTo(headerClear.AsSpan(FileHeaderLegacyPayloadSize));

            var headerCt = new byte[FileHeaderPayloadSize];
            var headerTag = new byte[TagLen];
            using (var gcm = new AesGcm(_masterkey.AesKey, TagLen))
            {
                gcm.Encrypt(headerNonce, headerClear, headerCt, headerTag, ReadOnlySpan<byte>.Empty);
            }

            using var output = new MemoryStream(FileHeaderSize + cleartext.Length + 64);
            output.Write(headerNonce);
            output.Write(headerCt);
            output.Write(headerTag);

            Span<byte> aad = stackalloc byte[8 + NonceLen];
            var offset = 0;
            ulong chunkNumber = 0;
            while (offset < cleartext.Length || (cleartext.Length == 0 && chunkNumber == 0))
            {
                // Empty file: still no content chunks (Cryptomator writes header only).
                if (cleartext.Length == 0)
                    break;

                var take = Math.Min(CleartextChunkSize, cleartext.Length - offset);
                var plainChunk = cleartext.Slice(offset, take);
                var chunkNonce = RandomNumberGenerator.GetBytes(NonceLen);
                var chunkCt = new byte[take];
                var chunkTag = new byte[TagLen];

                BinaryPrimitives.WriteUInt64BigEndian(aad[..8], chunkNumber);
                headerNonce.CopyTo(aad[8..]);

                using (var gcm = new AesGcm(fileKey, TagLen))
                {
                    gcm.Encrypt(chunkNonce, plainChunk, chunkCt, chunkTag, aad);
                }

                output.Write(chunkNonce);
                output.Write(chunkCt);
                output.Write(chunkTag);

                offset += take;
                chunkNumber++;
                if (offset >= cleartext.Length)
                    break;
            }

            CryptographicOperations.ZeroMemory(headerClear);
            return output.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }


    /// <summary>
    /// Streaming form of <see cref="EncryptContent"/>: reads cleartext from <paramref name="input"/> and
    /// writes the same format-8 ciphertext (header + 32 KiB chunks) to <paramref name="output"/> using
    /// fixed-size buffers, so memory does not grow with the file size and files over 2 GiB (which cannot
    /// fit in one byte[]) can be encrypted. Returns the ciphertext length.
    /// </summary>
    public async Task<long> EncryptContentToStreamAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        var headerNonce = RandomNumberGenerator.GetBytes(NonceLen);
        var fileKey = RandomNumberGenerator.GetBytes(32);
        var headerClear = new byte[FileHeaderPayloadSize];
        try
        {
            headerClear.AsSpan(0, FileHeaderLegacyPayloadSize).Fill(0xFF);
            fileKey.CopyTo(headerClear.AsSpan(FileHeaderLegacyPayloadSize));

            var headerCt = new byte[FileHeaderPayloadSize];
            var headerTag = new byte[TagLen];
            using (var gcm = new AesGcm(_masterkey.AesKey, TagLen))
            {
                gcm.Encrypt(headerNonce, headerClear, headerCt, headerTag, ReadOnlySpan<byte>.Empty);
            }
            await output.WriteAsync(headerNonce, ct).ConfigureAwait(false);
            await output.WriteAsync(headerCt, ct).ConfigureAwait(false);
            await output.WriteAsync(headerTag, ct).ConfigureAwait(false);
            long written = FileHeaderSize;

            var plain = new byte[CleartextChunkSize];
            var chunkCt = new byte[CleartextChunkSize];
            var chunkTag = new byte[TagLen];
            var aad = new byte[8 + NonceLen];
            headerNonce.CopyTo(aad.AsSpan(8));
            ulong chunkNumber = 0;
            while (true)
            {
                var take = 0;
                while (take < CleartextChunkSize)
                {
                    var n = await input.ReadAsync(plain.AsMemory(take, CleartextChunkSize - take), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    take += n;
                }
                if (take == 0) break; // empty file or exact chunk boundary at EOF: header only / done

                var chunkNonce = RandomNumberGenerator.GetBytes(NonceLen);
                BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(0, 8), chunkNumber);
                using (var gcm = new AesGcm(fileKey, TagLen))
                {
                    gcm.Encrypt(chunkNonce, plain.AsSpan(0, take), chunkCt.AsSpan(0, take), chunkTag, aad);
                }
                await output.WriteAsync(chunkNonce, ct).ConfigureAwait(false);
                await output.WriteAsync(chunkCt.AsMemory(0, take), ct).ConfigureAwait(false);
                await output.WriteAsync(chunkTag, ct).ConfigureAwait(false);
                written += NonceLen + take + TagLen;
                chunkNumber++;
                if (take < CleartextChunkSize) break;
            }
            return written;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
            CryptographicOperations.ZeroMemory(headerClear);
        }
    }    /// <summary>
    /// Cleartext payload length implied by Cryptomator format-8 ciphertext length
    /// (header + per-chunk nonce/tag overhead). Used for CfAPI placeholder FileSize
    /// so Explorer triggers FETCH_DATA with a non-zero logical size.
    /// </summary>
    public static long EstimateCleartextSize(long ciphertextLength)
    {
        if (ciphertextLength < FileHeaderSize)
            return 0;
        long remaining = ciphertextLength - FileHeaderSize;
        long clear = 0;
        const int maxCipherChunk = NonceLen + CleartextChunkSize + TagLen;
        const int overhead = NonceLen + TagLen;
        while (remaining > 0)
        {
            var thisLen = Math.Min(remaining, maxCipherChunk);
            if (thisLen <= overhead)
                break;
            clear += thisLen - overhead;
            remaining -= thisLen;
        }
        return clear;
    }

    /// <summary>Ciphertext bytes per full content chunk: 12-byte nonce + 32 KiB + 16-byte tag = 32,796.</summary>
    public const int CiphertextChunkSize = NonceLen + CleartextChunkSize + TagLen;

    /// <summary>
    /// Decrypts and authenticates a format-8 file header (68 bytes) with the master key. Returns the
    /// 32-byte per-file key and the 12-byte header nonce (needed for chunk AAD). Caller zeroes both.
    /// </summary>
    internal (byte[] FileKey, byte[] HeaderNonce) DecryptFileHeader(ReadOnlySpan<byte> header)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (header.Length < FileHeaderSize)
            throw new CryptographicException("ciphertext shorter than file header");
        var headerNonce = header[..NonceLen].ToArray();
        var headerClear = new byte[FileHeaderPayloadSize];
        try
        {
            using (var gcm = new AesGcm(_masterkey.AesKey, TagLen))
            {
                gcm.Decrypt(headerNonce, header.Slice(NonceLen, FileHeaderPayloadSize),
                    header.Slice(NonceLen + FileHeaderPayloadSize, TagLen), headerClear, ReadOnlySpan<byte>.Empty);
            }
            return (headerClear.AsSpan(FileHeaderLegacyPayloadSize, 32).ToArray(), headerNonce);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(headerNonce);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(headerClear);
        }
    }

    /// <summary>
    /// Decrypts and authenticates one content chunk (<c>nonce ‖ ciphertext ‖ tag</c>) for
    /// <paramref name="chunkNumber"/>. Throws <see cref="CryptographicException"/> when the tag or the
    /// chunk number (AAD) does not match. Returns the cleartext chunk.
    /// </summary>
    internal byte[] DecryptChunk(ReadOnlySpan<byte> fileKey, ReadOnlySpan<byte> headerNonce, ulong chunkNumber, ReadOnlySpan<byte> cipherChunk)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cipherChunk.Length < NonceLen + TagLen || cipherChunk.Length > CiphertextChunkSize)
            throw new CryptographicException("invalid content chunk length");
        var ctLen = cipherChunk.Length - NonceLen - TagLen;
        var plain = new byte[ctLen];
        Span<byte> aad = stackalloc byte[8 + NonceLen];
        BinaryPrimitives.WriteUInt64BigEndian(aad[..8], chunkNumber);
        headerNonce.CopyTo(aad[8..]);
        try
        {
            using var gcm = new AesGcm(fileKey, TagLen);
            gcm.Decrypt(cipherChunk[..NonceLen], cipherChunk.Slice(NonceLen, ctLen), cipherChunk.Slice(NonceLen + ctLen, TagLen), plain, aad);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plain);
            throw;
        }
        return plain;
    }

    public byte[] DecryptContent(ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < FileHeaderSize)
            throw new CryptographicException("ciphertext shorter than file header");

        var headerNonce = ciphertext[..NonceLen].ToArray();
        var headerCt = ciphertext.Slice(NonceLen, FileHeaderPayloadSize).ToArray();
        var headerTag = ciphertext.Slice(NonceLen + FileHeaderPayloadSize, TagLen).ToArray();

        var headerClear = new byte[FileHeaderPayloadSize];
        using (var gcm = new AesGcm(_masterkey.AesKey, TagLen))
        {
            gcm.Decrypt(headerNonce, headerCt, headerTag, headerClear, ReadOnlySpan<byte>.Empty);
        }

        var fileKey = headerClear.AsSpan(FileHeaderLegacyPayloadSize, 32).ToArray();
        try
        {
            var clear = new MemoryStream();
            var offset = FileHeaderSize;
            ulong chunkNumber = 0;
            var cipherChunkSize = NonceLen + CleartextChunkSize + TagLen;
            Span<byte> aad = stackalloc byte[8 + NonceLen];

            while (offset < ciphertext.Length)
            {
                var remaining = ciphertext.Length - offset;
                var thisLen = Math.Min(remaining, cipherChunkSize);
                if (thisLen < NonceLen + TagLen)
                    throw new CryptographicException("truncated content chunk");

                var chunk = ciphertext.Slice(offset, thisLen);
                var chunkNonce = chunk[..NonceLen].ToArray();
                var chunkCt = chunk.Slice(NonceLen, thisLen - NonceLen - TagLen).ToArray();
                var chunkTag = chunk.Slice(thisLen - TagLen, TagLen).ToArray();

                BinaryPrimitives.WriteUInt64BigEndian(aad[..8], chunkNumber);
                headerNonce.CopyTo(aad[8..]);

                var plainChunk = new byte[chunkCt.Length];
                using (var gcm = new AesGcm(fileKey, TagLen))
                {
                    gcm.Decrypt(chunkNonce, chunkCt, chunkTag, plainChunk, aad);
                }
                clear.Write(plainChunk);
                offset += thisLen;
                chunkNumber++;
            }

            return clear.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
            CryptographicOperations.ZeroMemory(headerClear);
        }
    }

    /// <summary>
    /// Streaming form of <see cref="DecryptContent"/>: reads ciphertext from <paramref name="input"/>
    /// and writes cleartext to <paramref name="output"/> with fixed-size buffers. Returns the cleartext length.
    /// </summary>
    public async Task<long> DecryptContentFromStreamAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        var header = new byte[FileHeaderSize];
        await input.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var headerNonce = header[..NonceLen];
        var headerClear = new byte[FileHeaderPayloadSize];
        using (var gcm = new AesGcm(_masterkey.AesKey, TagLen))
        {
            gcm.Decrypt(headerNonce, header.AsSpan(NonceLen, FileHeaderPayloadSize), header.AsSpan(NonceLen + FileHeaderPayloadSize, TagLen), headerClear, ReadOnlySpan<byte>.Empty);
        }
        var fileKey = headerClear.AsSpan(FileHeaderLegacyPayloadSize, 32).ToArray();
        try
        {
            const int cipherChunkSize = NonceLen + CleartextChunkSize + TagLen;
            var buf = new byte[cipherChunkSize];
            var plain = new byte[CleartextChunkSize];
            var aad = new byte[8 + NonceLen];
            headerNonce.CopyTo(aad.AsSpan(8));
            ulong chunkNumber = 0;
            long written = 0;
            while (true)
            {
                var got = 0;
                while (got < cipherChunkSize)
                {
                    var n = await input.ReadAsync(buf.AsMemory(got, cipherChunkSize - got), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    got += n;
                }
                if (got == 0) break;
                if (got < NonceLen + TagLen)
                    throw new CryptographicException("truncated content chunk");
                var ctLen = got - NonceLen - TagLen;
                BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(0, 8), chunkNumber);
                using (var gcm = new AesGcm(fileKey, TagLen))
                {
                    gcm.Decrypt(buf.AsSpan(0, NonceLen), buf.AsSpan(NonceLen, ctLen), buf.AsSpan(NonceLen + ctLen, TagLen), plain.AsSpan(0, ctLen), aad);
                }
                await output.WriteAsync(plain.AsMemory(0, ctLen), ct).ConfigureAwait(false);
                written += ctLen;
                chunkNumber++;
                if (got < cipherChunkSize) break;
            }
            return written;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
            CryptographicOperations.ZeroMemory(headerClear);
        }
    }

    private AesSiv Siv
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _siv.Value!;
        }
    }

    public void Dispose()
    {
        lock (_sivInstancesLock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var siv in _sivInstances) siv.Dispose();
            _sivInstances.Clear();
        }
        _siv.Dispose();
        if (_ownsMasterkey)
            _masterkey.Dispose();
    }
}
