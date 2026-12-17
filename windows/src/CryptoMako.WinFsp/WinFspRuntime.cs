using Microsoft.Win32;

namespace CryptoMako.WinFsp;

/// <summary>
/// Detects whether the WinFsp driver/runtime is installed, without loading any WinFsp DLL and without
/// touching any <c>Fsp.*</c> type, so the app can start normally when WinFsp is missing.
/// Reads <c>HKLM\SOFTWARE\WOW6432Node\WinFsp\InstallDir</c> (then <c>HKLM\SOFTWARE\WinFsp\InstallDir</c>)
/// and checks for <c>bin\winfsp-x64.dll</c> underneath.
/// </summary>
public sealed class WinFspRuntime
{
    public const string RegistryPathWow64 = @"SOFTWARE\WOW6432Node\WinFsp";
    public const string RegistryPathNative = @"SOFTWARE\WinFsp";
    public const string InstallDirValue = "InstallDir";
    public const string DownloadUrl = "https://winfsp.dev/rel/";
    public const string WingetInstallCommand = "winget install WinFsp.WinFsp";

    private readonly Func<string, string?> _readInstallDir;
    private readonly Func<string, bool> _fileExists;

    /// <summary>Default runtime check against the real registry and file system.</summary>
    public WinFspRuntime() : this(ReadInstallDirFromRegistry, File.Exists) { }

    /// <summary>Injectable probe for tests: registry reader (key path to InstallDir) and file existence check.</summary>
    public WinFspRuntime(Func<string, string?> readInstallDir, Func<string, bool> fileExists)
    {
        _readInstallDir = readInstallDir ?? throw new ArgumentNullException(nameof(readInstallDir));
        _fileExists = fileExists ?? throw new ArgumentNullException(nameof(fileExists));
    }

    /// <summary>Install directory reported by the registry, or null when WinFsp is not registered.</summary>
    public string? InstallDir
    {
        get
        {
            foreach (var key in new[] { RegistryPathWow64, RegistryPathNative })
            {
                string? dir;
                try { dir = _readInstallDir(key); }
                catch { dir = null; }
                if (!string.IsNullOrWhiteSpace(dir))
                    return dir;
            }
            return null;
        }
    }

    /// <summary>Full path of the native x64 DLL when installed, otherwise null.</summary>
    public string? NativeDllPath
    {
        get
        {
            var dir = InstallDir;
            if (dir is null) return null;
            var dll = Path.Combine(dir, "bin", "winfsp-x64.dll");
            try { return _fileExists(dll) ? dll : null; }
            catch { return null; }
        }
    }

    public bool IsInstalled => NativeDllPath is not null;

    /// <summary>Plain-language guidance shown when WinFsp is missing.</summary>
    public static string MissingMessage =>
        "WinFsp is required to open vaults as a drive in Explorer. Install it from " + DownloadUrl +
        " or run \"" + WingetInstallCommand + "\" in a terminal, then try again.";

    private static string? ReadInstallDirFromRegistry(string subKey)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Registry.LocalMachine.OpenSubKey(subKey);
        return key?.GetValue(InstallDirValue) as string;
    }
}
