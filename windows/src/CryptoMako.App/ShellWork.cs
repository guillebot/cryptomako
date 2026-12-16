namespace CryptoMako.App;

/// <summary>
/// Cloud Files shell calls (WinRT StorageProviderSyncRootManager.Unregister, CfDisconnectSyncRoot,
/// sync-root delete) are synchronous and scale with the number of placeholders under the sync root.
/// They must never start on the WinUI dispatcher thread: a vault mirroring a large backup
/// (hundreds of thousands of files) kept the UI thread busy for many minutes at launch.
/// </summary>
public static class ShellWork
{
    public static Task RunOffCallerAsync(Func<Task> work) => Task.Run(work);

    public static Task RunOffCallerAsync(Action work) => Task.Run(work);

    public static Task<T> RunOffCallerAsync<T>(Func<T> work) => Task.Run(work);
}
