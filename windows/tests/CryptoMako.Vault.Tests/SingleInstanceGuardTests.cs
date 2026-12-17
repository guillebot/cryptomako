using CryptoMako.App;
using Xunit;

namespace CryptoMako.Vault.Tests;

public class SingleInstanceGuardTests
{
    private static string NewScope() =>
        Path.Combine(Path.GetTempPath(), "cm-single-" + Guid.NewGuid().ToString("N"), "CryptoMako");

    [Fact]
    public void First_acquire_succeeds_second_fails_and_signals_activation()
    {
        var scope = NewScope();
        using var first = new SingleInstanceGuard(scope);
        Assert.True(first.TryAcquire());
        Assert.True(first.IsPrimary);

        using var activated = new ManualResetEventSlim(false);
        first.StartActivationListener(() => activated.Set());

        // A second launch runs in another process; a separate thread models its own mutex ownership.
        bool secondAcquired = true;
        bool signaled = false;
        var t = new Thread(() =>
        {
            using var second = new SingleInstanceGuard(scope);
            secondAcquired = second.TryAcquire();
            if (!secondAcquired) signaled = second.SignalExistingInstance();
        });
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(10)));

        Assert.False(secondAcquired);
        Assert.True(signaled);
        Assert.True(activated.Wait(TimeSpan.FromSeconds(10)), "primary instance was not asked to activate");
    }

    [Fact]
    public void Second_guard_on_same_thread_also_sees_mutex_held()
    {
        var scope = NewScope();
        using var first = new SingleInstanceGuard(scope);
        Assert.True(first.TryAcquire());
        bool second = true;
        var t = new Thread(() => { using var g = new SingleInstanceGuard(scope); second = g.TryAcquire(); });
        t.Start();
        t.Join();
        Assert.False(second);
    }

    [Fact]
    public void Disposing_primary_lets_next_launch_become_primary()
    {
        var scope = NewScope();
        var first = new SingleInstanceGuard(scope);
        Assert.True(first.TryAcquire());
        first.Dispose();
        first.Dispose(); // idempotent

        bool next = false;
        var t = new Thread(() =>
        {
            using var g = new SingleInstanceGuard(scope);
            next = g.TryAcquire();
        });
        t.Start();
        t.Join();
        Assert.True(next);
    }

    [Fact]
    public void Releasing_from_another_thread_than_the_acquirer_works()
    {
        var scope = NewScope();
        var first = new SingleInstanceGuard(scope);
        Assert.True(first.TryAcquire());
        var d = new Thread(first.Dispose);
        d.Start();
        d.Join();

        using var next = new SingleInstanceGuard(scope);
        Assert.True(next.TryAcquire());
    }

    [Fact]
    public void Different_config_scopes_do_not_block_each_other()
    {
        var a = NewScope();
        var b = NewScope();
        using var ga = new SingleInstanceGuard(a);
        using var gb = new SingleInstanceGuard(b);
        Assert.True(ga.TryAcquire());
        Assert.True(gb.TryAcquire());
        Assert.NotEqual(ga.MutexName, gb.MutexName);
        Assert.NotEqual(ga.ActivationEventName, gb.ActivationEventName);
    }

    [Fact]
    public void Scope_is_deterministic_and_ignores_case_and_trailing_separator_on_windows()
    {
        var scope = NewScope();
        Assert.Equal(SingleInstanceGuard.ScopeIdFor(scope), SingleInstanceGuard.ScopeIdFor(scope));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(SingleInstanceGuard.ScopeIdFor(scope), SingleInstanceGuard.ScopeIdFor(scope.ToUpperInvariant() + "\\"));
            using var g = new SingleInstanceGuard(scope);
            Assert.StartsWith(@"Local\CryptoMako.Desktop.Instance.", g.MutexName);
            Assert.StartsWith(@"Local\CryptoMako.Desktop.Activate.", g.ActivationEventName);
        }
    }

    [Fact]
    public void Test_scope_differs_from_the_real_installed_app_scope()
    {
        // Tests run with an isolated temp CRYPTOMAKO_APPDATA_DIR, so they can never signal or block the live app.
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako");
        Assert.NotEqual(SingleInstanceGuard.ScopeIdFor(real), SingleInstanceGuard.ScopeIdFor(AppPaths.ConfigDir));
        using var live = new SingleInstanceGuard(real);
        using var test = SingleInstanceGuard.ForCurrentConfig();
        Assert.NotEqual(live.MutexName, test.MutexName);
    }

    [Fact]
    public void Abandoned_mutex_counts_as_acquired()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scope = NewScope();
        using var probe = new SingleInstanceGuard(scope);
        // Simulate a crashed primary: a thread takes the named mutex and dies without releasing it.
        var crasher = new Thread(() =>
        {
            var m = new Mutex(false, probe.MutexName);
            m.WaitOne();
            // exit without ReleaseMutex -> abandoned (keep m rooted until thread ends)
            GC.KeepAlive(m);
        });
        crasher.Start();
        crasher.Join();

        using var next = new SingleInstanceGuard(scope);
        Assert.True(next.TryAcquire());
        Assert.True(next.IsPrimary);
    }
}

public class MainWindowVisibilityPolicyTests
{
    [Fact]
    public void Clicking_X_minimizes_to_taskbar_instead_of_hiding()
    {
        Assert.Equal(MainWindowCloseAction.MinimizeToTaskbar, MainWindowVisibilityPolicy.OnCloseRequested(isQuitting: false, forceClose: false));
    }

    [Fact]
    public void Quit_still_closes_the_window()
    {
        Assert.Equal(MainWindowCloseAction.Close, MainWindowVisibilityPolicy.OnCloseRequested(isQuitting: true, forceClose: false));
        Assert.Equal(MainWindowCloseAction.Close, MainWindowVisibilityPolicy.OnCloseRequested(isQuitting: false, forceClose: true));
    }

    [Fact]
    public void Minimizing_never_hides_and_window_stays_in_switchers()
    {
        Assert.Equal(MainWindowCloseAction.Keep, MainWindowVisibilityPolicy.OnMinimized());
        Assert.True(MainWindowVisibilityPolicy.ShownInSwitchers);
    }

    [Fact]
    public void Desktop_window_code_never_hides_the_main_window()
    {
        var desktop = FindDesktopDir();
        if (desktop is null) return; // source tree not available (e.g. packaged test run)
        foreach (var file in new[] { "MainWindow.xaml.cs", "App.xaml.cs" })
        {
            var src = File.ReadAllText(Path.Combine(desktop, file));
            Assert.DoesNotContain("_appWindow.Hide()", src);
            Assert.DoesNotContain("HideToTray()", src);
            Assert.DoesNotContain("SW_HIDE", src);
        }
        var mw = File.ReadAllText(Path.Combine(desktop, "MainWindow.xaml.cs"));
        Assert.Contains("MinimizeToTaskbar()", mw);
    }

    private static string? FindDesktopDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "CryptoMako.Desktop");
            if (File.Exists(Path.Combine(candidate, "MainWindow.xaml.cs"))) return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}

public class TrayIconAssetsTests
{
    [Fact]
    public void Resolves_tray_ico_from_unpackaged_assets_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "cm-tray-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Assets"));
        try
        {
            Assert.Null(TrayIconAssets.ResolveIconPath(root));
            File.WriteAllBytes(Path.Combine(root, "Assets", "AppIcon.ico"), new byte[] { 0 });
            Assert.Equal(Path.Combine(root, "Assets", "AppIcon.ico"), TrayIconAssets.ResolveIconPath(root));
            File.WriteAllBytes(Path.Combine(root, "Assets", "tray.ico"), new byte[] { 0 });
            Assert.Equal(Path.Combine(root, "Assets", "tray.ico"), TrayIconAssets.ResolveIconPath(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Repo_tray_icon_is_a_valid_multi_size_ico()
    {
        var desktop = FindDesktopDir();
        if (desktop is null) return;
        var path = TrayIconAssets.ResolveIconPath(desktop);
        Assert.NotNull(path);
        var bytes = File.ReadAllBytes(path!);
        Assert.True(bytes.Length > 6);
        Assert.Equal(0, BitConverter.ToUInt16(bytes, 0)); // reserved
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 2)); // type icon
        var count = BitConverter.ToUInt16(bytes, 4);
        Assert.True(count >= 1);
        var sizes = new List<int>();
        for (var i = 0; i < count; i++)
        {
            int w = bytes[6 + 16 * i];
            sizes.Add(w == 0 ? 256 : w);
        }
        Assert.Contains(16, sizes);
        Assert.Contains(32, sizes);
    }

    private static string? FindDesktopDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "CryptoMako.Desktop");
            if (File.Exists(Path.Combine(candidate, "MainWindow.xaml.cs"))) return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}

public class ExplorerDisconnectAsyncTests
{
    private sealed class BlockingViewer : IExplorerViewer
    {
        public readonly ManualResetEventSlim Release = new(false);
        public readonly ManualResetEventSlim Entered = new(false);
        public int Calls;
        public bool IsConnected { get; private set; } = true;
        public void Disconnect()
        {
            Interlocked.Increment(ref Calls);
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(60));
            IsConnected = false;
        }
    }

    [Fact]
    public async Task Disconnect_does_not_block_caller_when_CfAPI_disconnect_stalls()
    {
        var viewer = new BlockingViewer();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await ExplorerDisconnect.RunAsync(viewer.Disconnect, TimeSpan.FromMilliseconds(500));
        sw.Stop();
        Assert.Equal(ExplorerDisconnectResult.TimedOut, result);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"returned after {sw.Elapsed}");
        Assert.True(viewer.Entered.Wait(TimeSpan.FromSeconds(5)));
        viewer.Release.Set();
    }

    [Fact]
    public async Task Disconnect_runs_off_the_calling_thread_and_reports_completion()
    {
        var caller = Environment.CurrentManagedThreadId;
        var ranOn = -1;
        var result = await ExplorerDisconnect.RunAsync(() => ranOn = Environment.CurrentManagedThreadId);
        Assert.Equal(ExplorerDisconnectResult.Disconnected, result);
        Assert.NotEqual(caller, ranOn);
    }

    [Fact]
    public async Task Disconnect_failure_is_reported_not_thrown()
    {
        var result = await ExplorerDisconnect.RunAsync(() => throw new IOException("boom"));
        Assert.Equal(ExplorerDisconnectResult.Failed, result);
    }
}

