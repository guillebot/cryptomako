using Xunit;
using System.Runtime.CompilerServices;
using CryptoMako.App;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Runs before any test: points every CryptoMako app-data path at a throwaway temp folder so the
/// suite never touches the real %APPDATA%\CryptoMako or %LOCALAPPDATA%\CryptoMako.
/// </summary>
internal static class TestAppDataIsolation
{
    internal static string Root { get; private set; } = "";

    [ModuleInitializer]
    internal static void Initialize()
    {
        Root = Path.Combine(Path.GetTempPath(), "cryptomako-tests-" + Guid.NewGuid().ToString("N"));
        var roaming = Path.Combine(Root, "Roaming", "CryptoMako");
        var local = Path.Combine(Root, "Local", "CryptoMako");
        Directory.CreateDirectory(roaming);
        Directory.CreateDirectory(local);
        Environment.SetEnvironmentVariable(AppPaths.TestIsolationEnv, "1");
        Environment.SetEnvironmentVariable(AppPaths.AppDataOverrideEnv, roaming);
        Environment.SetEnvironmentVariable(AppPaths.LocalAppDataOverrideEnv, local);
    }
}

public class TestAppDataIsolationTests
{
    private static string RealRoaming => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako");

    [Fact]
    public void AppPaths_resolve_to_temp_not_real_appdata()
    {
        var temp = Path.GetFullPath(Path.GetTempPath());
        Assert.StartsWith(temp, Path.GetFullPath(AppPaths.ConfigDir), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(temp, Path.GetFullPath(AppPaths.LocalDataDir), StringComparison.OrdinalIgnoreCase);
        Assert.False(Path.GetFullPath(AppPaths.BackupSourcesPath).StartsWith(RealRoaming, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Guard_throws_when_override_points_at_real_appdata()
    {
        var saved = Environment.GetEnvironmentVariable(AppPaths.AppDataOverrideEnv);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.AppDataOverrideEnv, RealRoaming);
            Assert.Throws<InvalidOperationException>(() => AppPaths.BackupSourcesPath);
            Environment.SetEnvironmentVariable(AppPaths.AppDataOverrideEnv, null);
            Assert.Throws<InvalidOperationException>(() => AppPaths.VaultsPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.AppDataOverrideEnv, saved);
        }
    }
}
