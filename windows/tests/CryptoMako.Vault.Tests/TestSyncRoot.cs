#pragma warning disable CA1416 // Windows-only test helper; callers skip on other OSes.
using System.Diagnostics;
using System.Text;
using CryptoMako.CfApi;
using Microsoft.Win32;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Throwaway Cloud Files sync root for tests. Always a unique folder under %TEMP% and a unique
/// account ("test-&lt;guid&gt;" → CryptoMako!SID!test-&lt;guid&gt;). Never touches the live
/// CryptoMako!SID!default root, %LOCALAPPDATA%\CryptoMako\SyncRoot, and never calls CleanupOrphans.
/// Dispose disconnects, unregisters and deletes the temp folder.
/// </summary>
internal sealed class TestSyncRoot : IAsyncDisposable
{
    internal const string SyncRootManagerKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\";

    public string BaseDir { get; }
    public string Root { get; }
    public string VaultDir { get; }
    public string Account { get; }
    public VaultSession Session { get; private set; }
    public CloudFilesProvider Provider { get; private set; }
    public string SyncRootId => ShellSyncRootIdFor(Account);

    private TestSyncRoot(string baseDir, string root, string vaultDir, string account, VaultSession session, CloudFilesProvider provider)
    {
        BaseDir = baseDir;
        Root = root;
        VaultDir = vaultDir;
        Account = account;
        Session = session;
        Provider = provider;
    }

    public static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134);

    public static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

    public static string FixtureVault => Path.Combine(RepoRoot, "fixtures", "vault");

    public static string Password =>
        File.ReadAllText(Path.Combine(RepoRoot, "fixtures", "PASSWORD")).TrimEnd('\n', '\r');

    public static string NewAccount() => "test-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>Same id format as the provider: CryptoMako!{SID}!{account}.</summary>
    public static string ShellSyncRootIdFor(string account)
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "S-1-0";
        return CloudFilesProvider.SyncRootIdPrefix + sid + "!" + account;
    }

    /// <summary>
    /// Creates a temp copy of the fixture vault (writes never touch fixtures/), registers and
    /// connects a sync root on it, and seeds root placeholders.
    /// </summary>
    public static async Task<TestSyncRoot> StartAsync(string displayName = "CryptoMako - Test", bool populate = true, bool copyVault = true)
    {
        var tag = Guid.NewGuid().ToString("N")[..12];
        var baseDir = Path.Combine(Path.GetTempPath(), "cm-cfapi-test-" + tag);
        var root = Path.Combine(baseDir, "SyncRoot");
        var vaultDir = copyVault ? Path.Combine(baseDir, "vault") : FixtureVault;
        Directory.CreateDirectory(root);
        if (copyVault) CopyTree(FixtureVault, vaultDir);
        var account = NewAccount();
        VaultSession? session = null;
        CloudFilesProvider? provider = null;
        try
        {
            session = VaultSession.UnlockLocal(vaultDir, Password);
            provider = new CloudFilesProvider(root) { DisplayName = displayName };
            var t = new TestSyncRoot(baseDir, root, vaultDir, account, session, provider);
            provider.AttachSession(session);
            provider.RegisterSyncRoot(account);
            provider.Connect();
            if (populate) await provider.PopulateRootPlaceholdersAsync(recursive: false);
            return t;
        }
        catch
        {
            try { provider?.Disconnect(); } catch { }
            try { provider?.UnregisterSyncRoot(account); } catch { }
            try { provider?.Dispose(); } catch { }
            try { session?.Dispose(); } catch { }
            TryDeleteTree(baseDir);
            throw;
        }
    }

    /// <summary>Simulates lock: disconnect + drop the session (sync root stays registered).</summary>
    public void Lock()
    {
        Provider.Disconnect();
        Provider.ClearCaches(Session);
        Session.Dispose();
    }

    /// <summary>Simulates unlock: new session on the same vault, reconnect.</summary>
    public void Unlock()
    {
        Session = VaultSession.UnlockLocal(VaultDir, Password);
        Provider.AttachSession(Session);
        Provider.Connect();
    }

    /// <summary>A second, independent session on the same vault (another device / remote change).</summary>
    public VaultSession OpenRemote() => VaultSession.UnlockLocal(VaultDir, Password);

    public string Fs(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    public static string? RegistryDisplayName(string syncRootId)
    {
        using var key = Registry.CurrentUser.OpenSubKey(SyncRootManagerKey + syncRootId);
        return key?.GetValue("DisplayNameResource") as string;
    }

    public static bool RegistryKeyExists(string syncRootId)
    {
        using var key = Registry.CurrentUser.OpenSubKey(SyncRootManagerKey + syncRootId);
        return key is not null;
    }

    public static int ProcessHandleCount()
    {
        using var me = Process.GetCurrentProcess();
        me.Refresh();
        return me.HandleCount;
    }

    /// <summary>Runs GetAttributes + listing in a separate process (like Explorer).</summary>
    public static string CrossProcessList(string path)
    {
        var script =
            "$p=$env:CM_TEST_PROBE; " +
            "try { $e=[IO.Directory]::GetFileSystemEntries($p); Write-Output ('LIST OK [' + (($e | ForEach-Object { [IO.Path]::GetFileName($_) }) -join '|') + ']') } " +
            "catch { Write-Output ('LIST ERR 0x{0:X8} ' -f $_.Exception.HResult + $_.Exception.Message) }";
        return RunPowerShell(script, path);
    }

    /// <summary>Reads a file's text in a separate process (hydration triggered by another process).</summary>
    public static string CrossProcessRead(string path)
    {
        var script =
            "$p=$env:CM_TEST_PROBE; " +
            "try { $t=[IO.File]::ReadAllText($p); Write-Output ('READ OK ' + $t.Length + ' ' + $t.Trim()) } " +
            "catch { Write-Output ('READ ERR 0x{0:X8} ' -f $_.Exception.HResult + $_.Exception.Message) }";
        return RunPowerShell(script, path);
    }

    /// <summary>Runs a PowerShell snippet in another process (CfAPI only notifies for other processes' I/O).</summary>
    public static string Ps(string script, int timeoutMs = 90000)
    {
        var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(
            "$ProgressPreference='SilentlyContinue'; $ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; try { " + script + " } catch { Write-Output ('PSERR ' + $_.Exception.Message) }"));
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + enc)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var pr = Process.Start(psi)!;
        var stdout = pr.StandardOutput.ReadToEndAsync();
        var stderr = pr.StandardError.ReadToEndAsync();
        if (!pr.WaitForExit(timeoutMs)) { try { pr.Kill(true); } catch { } return "PSERR timeout"; }
        return (stdout.Result + stderr.Result).Replace("\r", "").Trim();
    }

    /// <summary>PowerShell single-quoted literal.</summary>
    public static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    private static string RunPowerShell(string script, string probe)
    {
        script = "$ProgressPreference='SilentlyContinue'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " + script;
        var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + enc)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.Environment["CM_TEST_PROBE"] = probe;
        using var pr = Process.Start(psi)!;
        var o = pr.StandardOutput.ReadToEnd();
        pr.WaitForExit(60000);
        return o.Replace("\r", "").Trim().Replace("\n", " | ");
    }

    public static async Task<bool> WaitUntilAsync(Func<Task<bool>> cond, int timeoutMs = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try { if (await cond()) return true; } catch { }
            await Task.Delay(200);
        }
        try { return await cond(); } catch { return false; }
    }

    public static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, dir)));
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(dst, Path.GetRelativePath(src, file)), overwrite: true);
    }

    public static void TryDeleteTree(string dir)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch { Thread.Sleep(200); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { Provider.Disconnect(); } catch { }
        try { Provider.UnregisterSyncRoot(Account); } catch { }
        try { Provider.Dispose(); } catch { }
        try { await Session.DisposeAsync(); } catch { }
        TryDeleteTree(BaseDir);
    }
}
