using System.Diagnostics;
using CryptoMako.App;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Startup freeze regression: after unlock, the Explorer connect ran on the WinUI dispatcher and its
/// synchronous prefix (WinRT Unregister + sync-root delete, which walk every placeholder) pinned the UI
/// thread at 100 % of one core for many minutes when the sync root mirrored a large backup.
/// Shell work must start off the caller's thread and must not block the caller.
/// </summary>
public class StartupShellWorkOffloadTests
{
    [Fact]
    public async Task Blocking_shell_work_does_not_run_on_or_block_the_calling_thread()
    {
        var caller = Environment.CurrentManagedThreadId;
        var ranOn = 0;
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);

        var sw = Stopwatch.StartNew();
        var task = ShellWork.RunOffCallerAsync(() =>
        {
            ranOn = Environment.CurrentManagedThreadId;
            started.Set();
            // Simulate a multi-minute Unregister / DeleteTree.
            release.Wait(TimeSpan.FromSeconds(30));
        });
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"caller was blocked for {sw.Elapsed}");
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)), "shell work never started");
        Assert.NotEqual(caller, ranOn);
        Assert.False(task.IsCompleted);
        release.Set();
        await task;
    }

    [Fact]
    public async Task Async_connect_prefix_runs_off_the_calling_thread()
    {
        var caller = Environment.CurrentManagedThreadId;
        var prefixThread = 0;
        var afterAwaitThread = 0;

        await ShellWork.RunOffCallerAsync(async () =>
        {
            // Synchronous prefix of ConnectAsync (orphan scrub, hard recreate).
            prefixThread = Environment.CurrentManagedThreadId;
            await Task.Delay(10).ConfigureAwait(false);
            afterAwaitThread = Environment.CurrentManagedThreadId;
        });

        Assert.NotEqual(0, prefixThread);
        Assert.NotEqual(caller, prefixThread);
        Assert.NotEqual(caller, afterAwaitThread);
    }

    [Fact]
    public async Task Result_and_exceptions_flow_back_to_the_caller()
    {
        Assert.Equal(42, await ShellWork.RunOffCallerAsync(() => 42));
        await Assert.ThrowsAsync<IOException>(() => ShellWork.RunOffCallerAsync(() => throw new IOException("scrub failed")));
    }
}
