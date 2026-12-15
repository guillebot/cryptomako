using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Generators;

namespace CryptoMako.Vault;

public sealed class MasterkeyFile
{
    public int Version { get; }
    public byte[] ScryptSalt { get; }
    public int ScryptCostParam { get; }
    public int ScryptBlockSize { get; }
    public byte[] PrimaryMasterKeyWrapped { get; }
    public byte[] HmacMasterKeyWrapped { get; }
    public byte[] VersionMac { get; }

    private MasterkeyFile(
        int version,
        byte[] scryptSalt,
        int scryptCostParam,
        int scryptBlockSize,
        byte[] primaryMasterKeyWrapped,
        byte[] hmacMasterKeyWrapped,
        byte[] versionMac)
    {
        Version = version;
        ScryptSalt = scryptSalt;
        ScryptCostParam = scryptCostParam;
        ScryptBlockSize = scryptBlockSize;
        PrimaryMasterKeyWrapped = primaryMasterKeyWrapped;
        HmacMasterKeyWrapped = hmacMasterKeyWrapped;
        VersionMac = versionMac;
    }

    public static MasterkeyFile Load(string path)
    {
        var json = File.ReadAllText(path);
        return Parse(json);
    }

    public static MasterkeyFile Parse(string json)
    {
        var dto = JsonSerializer.Deserialize<Dto>(json)
            ?? throw new InvalidDataException("empty masterkey.cryptomator");
        if (string.IsNullOrEmpty(dto.ScryptSalt)
            || string.IsNullOrEmpty(dto.PrimaryMasterKey)
            || string.IsNullOrEmpty(dto.HmacMasterKey)
            || string.IsNullOrEmpty(dto.VersionMac))
            throw new InvalidDataException("malformed masterkey.cryptomator");

        return new MasterkeyFile(
            dto.Version,
            EncodingUtil.Base64(dto.ScryptSalt),
            dto.ScryptCostParam,
            dto.ScryptBlockSize,
            EncodingUtil.Base64(dto.PrimaryMasterKey),
            EncodingUtil.Base64(dto.HmacMasterKey),
            EncodingUtil.Base64(dto.VersionMac));
    }

    /// <summary>Scrypt bounds shared with the macOS, Linux and iOS clients.</summary>
    public const int MaxScryptCostParam = 1 << 20;
    public const int MaxScryptBlockSize = 16;

    /// <summary>
    /// The masterkey file lives in the bucket, so its cost parameters are untrusted:
    /// a huge N or r makes unlock allocate gigabytes (128*r*N bytes) and hang.
    /// Requires N to be a power of two in 2..2^20 and r in 1..16.
    /// </summary>
    public static void CheckScryptParams(int costParam, int blockSize)
    {
        if (costParam <= 1 || (costParam & (costParam - 1)) != 0)
            throw new UnsafeKeyDerivationException($"scryptCostParam {costParam} is not a power of two above 1");
        if (costParam > MaxScryptCostParam)
            throw new UnsafeKeyDerivationException($"scryptCostParam {costParam} is above the limit {MaxScryptCostParam}");
        if (blockSize < 1 || blockSize > MaxScryptBlockSize)
            throw new UnsafeKeyDerivationException($"scryptBlockSize {blockSize} is outside 1..{MaxScryptBlockSize}");
    }

    public Masterkey Unlock(string passphrase)
    {
        CheckScryptParams(ScryptCostParam, ScryptBlockSize);
        var pw = Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC));
        try
        {
            var kek = SCrypt.Generate(pw, ScryptSalt, ScryptCostParam, ScryptBlockSize, 1, 32);
            try
            {
                byte[] aesKey;
                byte[] macKey;
                try
                {
                    aesKey = AesKeyWrap.Unwrap(kek, PrimaryMasterKeyWrapped);
                    macKey = AesKeyWrap.Unwrap(kek, HmacMasterKeyWrapped);
                }
                catch (CryptographicException)
                {
                    throw new UnauthorizedAccessException("Invalid vault password.");
                }

                VerifyVersionMac(macKey);
                return new Masterkey(aesKey, macKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pw);
        }
    }

    /// <summary>
    /// Serializes a new masterkey.cryptomator for <paramref name="masterkey"/> (Cryptomator defaults:
    /// version 999, scrypt N=2^15 r=8 p=1, 8-byte salt, HMAC-SHA256 over big-endian uint32 version).
    /// </summary>
    public static string CreateJson(Masterkey masterkey, string passphrase, int scryptCostParam = 1 << 15, int scryptBlockSize = 8)
    {
        CheckScryptParams(scryptCostParam, scryptBlockSize);
        const int version = 999;
        var salt = RandomNumberGenerator.GetBytes(8);
        var pw = Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC));
        var kek = SCrypt.Generate(pw, salt, scryptCostParam, scryptBlockSize, 1, 32);
        try
        {
            var prim = AesKeyWrap.Wrap(kek, masterkey.AesKey);
            var hmac = AesKeyWrap.Wrap(kek, masterkey.MacKey);
            Span<byte> versionBe = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(versionBe, version);
            var versionMac = HMACSHA256.HashData(masterkey.MacKey, versionBe);
            var dto = new Dto
            {
                Version = version,
                ScryptSalt = Convert.ToBase64String(salt),
                ScryptCostParam = scryptCostParam,
                ScryptBlockSize = scryptBlockSize,
                PrimaryMasterKey = Convert.ToBase64String(prim),
                HmacMasterKey = Convert.ToBase64String(hmac),
                VersionMac = Convert.ToBase64String(versionMac),
            };
            return JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(pw);
        }
    }

    private void VerifyVersionMac(byte[] macKey)
    {
        Span<byte> versionBe = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(versionBe, (uint)Version);
        var calculated = HMACSHA256.HashData(macKey, versionBe);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(calculated, VersionMac))
                throw new InvalidDataException("incorrect version or versionMac");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(calculated);
        }
    }

    private sealed class Dto
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("scryptSalt")]
        public string? ScryptSalt { get; set; }

        [JsonPropertyName("scryptCostParam")]
        public int ScryptCostParam { get; set; }

        [JsonPropertyName("scryptBlockSize")]
        public int ScryptBlockSize { get; set; }

        [JsonPropertyName("primaryMasterKey")]
        public string? PrimaryMasterKey { get; set; }

        [JsonPropertyName("hmacMasterKey")]
        public string? HmacMasterKey { get; set; }

        [JsonPropertyName("versionMac")]
        public string? VersionMac { get; set; }
    }
}

/// <summary>Refusing to unlock because masterkey scrypt parameters are out of bounds.</summary>
public sealed class UnsafeKeyDerivationException : IOException
{
    public UnsafeKeyDerivationException(string detail) : base("refusing to unlock: " + detail) { }
}
