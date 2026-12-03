using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CryptoMako.Vault;
using Dorssel.Security.Cryptography;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>1.0.23 security review fixes: name rules, scrypt bounds, secret file mode.</summary>
public class SecurityHardeningTests
{
    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\0b")]
    [InlineData("Icon\r")]
    [InlineData("tab\there")]
    [InlineData("del\u007F")]
    [InlineData("c1\u0085")]
    public void NameRules_reject_everywhere(string name)
    {
        Assert.False(VaultName.IsValid(name, windowsRules: false));
        Assert.False(VaultName.IsValid(name, windowsRules: true));
    }

    [Theory]
    [InlineData("back\\slash")]
    [InlineData("colon:stream")]
    [InlineData("star*")]
    [InlineData("q?")]
    [InlineData("quote\"")]
    [InlineData("lt<")]
    [InlineData("gt>")]
    [InlineData("pipe|")]
    public void NameRules_reject_windows_reserved_only_on_windows(string name)
    {
        Assert.True(VaultName.IsValid(name, windowsRules: false));
        Assert.False(VaultName.IsValid(name, windowsRules: true));
    }

    [Theory]
    [InlineData("hello.txt")]
    [InlineData("...")]
    [InlineData(".hidden")]
    [InlineData("a..b")]
    [InlineData("café résumé.txt")]
    public void NameRules_allow_normal_names(string name)
    {
        Assert.True(VaultName.IsValid(name, windowsRules: true));
    }

    [Fact]
    public void Cryptor_refuses_to_encrypt_unsafe_names()
    {
        using var mk = NewMasterkey();
        using var c = new Cryptor(mk);
        foreach (var bad in new[] { "..", ".", "a\0b", "a/b", "Icon\r" })
            Assert.Throws<InvalidVaultNameException>(() => c.EncryptFileName(bad, ReadOnlySpan<byte>.Empty));
    }

    /// <summary>A vault-key holder can encrypt ".."; decrypting it must fail closed.</summary>
    [Fact]
    public void Cryptor_refuses_forged_unsafe_decrypted_names()
    {
        using var mk = NewMasterkey();
        using var c = new Cryptor(mk);
        var sivKey = mk.SivKey;
        using var siv = new AesSiv(sivKey);
        foreach (var bad in new[] { "..", ".", "evil\u0001name", "Icon\r" })
        {
            var clear = Encoding.UTF8.GetBytes(bad);
            var ct = new byte[clear.Length + 16];
            siv.Encrypt(clear, ct, Array.Empty<byte>());
            var b64 = Convert.ToBase64String(ct).Replace('+', '-').Replace('/', '_');
            Assert.Throws<InvalidVaultNameException>(() => c.DecryptFileName(b64, ReadOnlySpan<byte>.Empty));
        }
        var ok = c.EncryptFileName("hello.txt", ReadOnlySpan<byte>.Empty);
        Assert.Equal("hello.txt", c.DecryptFileName(ok, ReadOnlySpan<byte>.Empty));
    }

    [Theory]
    [InlineData(32768, 8, true)]
    [InlineData(1 << 20, 16, true)]
    [InlineData(1 << 21, 8, false)]
    [InlineData(32768, 17, false)]
    [InlineData(0, 8, false)]
    [InlineData(-32768, 8, false)]
    [InlineData(30000, 8, false)]
    [InlineData(32768, 0, false)]
    public void Scrypt_bounds(int n, int r, bool ok)
    {
        if (ok) MasterkeyFile.CheckScryptParams(n, r);
        else Assert.Throws<UnsafeKeyDerivationException>(() => MasterkeyFile.CheckScryptParams(n, r));
    }

    [Theory]
    [InlineData(1 << 21, 8)]
    [InlineData(1 << 15, 32)]
    public void Unlock_refuses_oversized_scrypt_before_deriving(int n, int r)
    {
        var b64 = Convert.ToBase64String(new byte[40]);
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["version"] = 999,
            ["scryptSalt"] = Convert.ToBase64String(new byte[8]),
            ["scryptCostParam"] = n,
            ["scryptBlockSize"] = r,
            ["primaryMasterKey"] = b64,
            ["hmacMasterKey"] = b64,
            ["versionMac"] = Convert.ToBase64String(new byte[32]),
        });
        var file = MasterkeyFile.Parse(json);
        Assert.Throws<UnsafeKeyDerivationException>(() => file.Unlock("pw"));
    }

    [Fact]
    public void FileSecretStore_writes_owner_only()
    {
        if (OperatingSystem.IsWindows()) return; // Credential Manager is used on Windows.
        var dir = Path.Combine(Path.GetTempPath(), "cm-secrets-" + Guid.NewGuid());
        var path = Path.Combine(dir, "secrets.json");
        try
        {
            var store = new FileSecretStore(path);
            store.SetSecret("acct", "value");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            store.SetSecret("acct", "value2");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal("value2", store.GetSecret("acct"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static Masterkey NewMasterkey()
    {
        var aes = new byte[32]; var mac = new byte[32];
        RandomNumberGenerator.Fill(aes); RandomNumberGenerator.Fill(mac);
        return new Masterkey(aes, mac);
    }
}
