using System.Text.Json;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

public class ExplorerVaultNamingTests
{
    private static VaultProfile P(string name, bool legacy = false, string? finderName = null)
    {
        var p = new VaultProfile { Name = name, UsesLegacyStorage = legacy };
        if (finderName is not null)
            p.ExtraKeys = new Dictionary<string, JsonElement>
            {
                ["finderName"] = JsonSerializer.SerializeToElement(finderName),
            };
        return p;
    }

    [Fact]
    public void NoVaultYetIsPlainCryptoMako()
    {
        Assert.Equal("CryptoMako", ExplorerVaultNaming.LabelFor(null));
    }

    [Theory]
    [InlineData("truenas-vault", null, "CryptoMako - truenas-vault")]
    [InlineData("truenas-vault", "CryptoMako - truenas", "CryptoMako - truenas")]
    [InlineData("truenas-vault", "Home", "CryptoMako - Home")]
    [InlineData("CryptoMako - truenas-vault", null, "CryptoMako - truenas-vault")]
    [InlineData("  Fotos  ", null, "CryptoMako - Fotos")]
    [InlineData("", null, "CryptoMako")]
    [InlineData("   ", "  ", "CryptoMako")]
    [InlineData("CryptoMako", null, "CryptoMako")]
    public void LegacyVaultOneGetsPrefixOnceLikeEveryVault(string name, string? finder, string expected)
    {
        Assert.Equal(expected, ExplorerVaultNaming.Label(name, finder, true));
        Assert.Equal(expected, ExplorerVaultNaming.LabelFor(P(name, legacy: true, finderName: finder)));
    }

    [Theory]
    [InlineData("Photos", null, "CryptoMako - Photos")]
    [InlineData("  Fotos  ", null, "CryptoMako - Fotos")]
    [InlineData("Photos", "Work", "CryptoMako - Work")]
    [InlineData("Photos", "   ", "CryptoMako - Photos")]
    [InlineData("Photos", "CryptoMako", "CryptoMako - Photos")]
    [InlineData("CryptoMako - Photos", null, "CryptoMako - Photos")]
    [InlineData("cryptomako - Photos", null, "CryptoMako - Photos")]
    [InlineData("CryptoMako - CryptoMako - Photos", null, "CryptoMako - Photos")]
    [InlineData("CryptoMako-Photos", null, "CryptoMako - Photos")]
    [InlineData("Photos", "CryptoMako - Work", "CryptoMako - Work")]
    [InlineData("CryptoMako", null, "CryptoMako - Vault")]
    [InlineData("", null, "CryptoMako - Vault")]
    [InlineData("CryptoMako - ", null, "CryptoMako - Vault")]
    public void OtherVaultsGetPrefixOnce(string name, string? finder, string expected) =>
        Assert.Equal(expected, ExplorerVaultNaming.Label(name, finder, false));

    [Fact]
    public void ProfileUsesFinderNameFromExtraKeys()
    {
        Assert.Equal("CryptoMako - Home", ExplorerVaultNaming.LabelFor(P("Photos", finderName: "CryptoMako - Home")));
        Assert.Equal("CryptoMako - Photos", ExplorerVaultNaming.LabelFor(P("Photos")));
    }

    [Fact]
    public void Hints()
    {
        Assert.Equal("Explorer shows this as \u201CCryptoMako - x\u201D.", ExplorerVaultNaming.Hint(ExplorerVaultNaming.LabelFor(P("x", legacy: true))));
        Assert.Equal("Explorer shows this as \u201CCryptoMako - Fotos\u201D.", ExplorerVaultNaming.HintForNewVault("Fotos", "bucket"));
        Assert.Equal("Explorer shows this as \u201CCryptoMako - my-bucket\u201D.", ExplorerVaultNaming.HintForNewVault("", "my-bucket"));
    }
}
