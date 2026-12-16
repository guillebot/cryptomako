using CryptoMako.App;
using Xunit;

namespace CryptoMako.Vault.Tests;

public class AppDataOverrideGuardTests
{
    [Theory]
    [InlineData("1", true, true)]
    [InlineData("1", false, false)]
    [InlineData(null, true, false)]
    [InlineData("0", true, false)]
    [InlineData("", false, false)]
    public void Overrides_need_isolation_flag_and_test_host(string? isolation, bool testHost, bool expected) =>
        Assert.Equal(expected, AppPaths.OverridesAllowed(isolation, testHost));

    [Theory]
    [InlineData("testhost", null, true)]
    [InlineData("testhost.x86", null, true)]
    [InlineData("dotnet", "testhost", true)]
    [InlineData("xunit.console", null, true)]
    [InlineData("CryptoMako.Desktop", "CryptoMako.Desktop", false)]
    [InlineData("cryptomako", "cryptomako", false)]
    [InlineData("powershell", null, false)]
    [InlineData(null, null, false)]
    public void Test_host_detection_by_name(string? proc, string? entry, bool expected) =>
        Assert.Equal(expected, AppPaths.LooksLikeTestHost(proc, entry));

    [Fact]
    public void This_test_run_is_a_test_host_and_overrides_apply()
    {
        Assert.True(AppPaths.IsTestHostProcess);
        Assert.True(AppPaths.OverridesHonored);
        var temp = Path.GetFullPath(Path.GetTempPath());
        Assert.StartsWith(temp, Path.GetFullPath(AppPaths.ConfigDir), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(temp, Path.GetFullPath(AppPaths.LocalDataDir), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Non_test_host_uses_real_folders_even_with_overrides_and_isolation_set()
    {
        // Simulate the app: same decision as Resolve, with isTestHost=false.
        Assert.False(AppPaths.OverridesAllowed("1", isTestHost: false));
        var real = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako"));
        Assert.False(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppPaths.AppDataOverrideEnv)));
        Assert.NotEqual(real, Path.GetFullPath(AppPaths.ConfigDir)); // tests themselves stay redirected
    }
}
