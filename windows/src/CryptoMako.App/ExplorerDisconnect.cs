namespace CryptoMako.App;

/// <summary>Outcome of an off-UI-thread Explorer viewer disconnect.</summary>
public enum ExplorerDisconnectResult
{
    NotConnected,
    Disconnected,
    /// <summary>CfDisconnectSyncRoot did not return within the timeout; it keeps running in the background.</summary>
    TimedOut,
    Failed,
}

/// <summary>
/// Runs CfAPI disconnects on the thread pool with a timeout. CfDisconnectSyncRoot waits for pending
/// CfAPI callbacks; calling it on the WinUI thread froze the whole app (Disconnect Explorer / Lock).
/// </summary>
public static class ExplorerDisconnect
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Runs <paramref name="disconnect"/> on the thread pool. Returns when it finishes, fails, or the
    /// timeout elapses, whichever comes first. Never throws.
    /// </summary>
    public static async Task<ExplorerDisconnectResult> RunAsync(Action disconnect, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(disconnect);
        var limit = timeout ?? DefaultTimeout;
        var work = Task.Run(() => disconnect());
        var done = await Task.WhenAny(work, Task.Delay(limit)).ConfigureAwait(false);
        if (done != work)
        {
            // Observe a later failure so it never becomes an unobserved task exception.
            _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return ExplorerDisconnectResult.TimedOut;
        }
        try
        {
            await work.ConfigureAwait(false);
            return ExplorerDisconnectResult.Disconnected;
        }
        catch
        {
            return ExplorerDisconnectResult.Failed;
        }
    }
}

