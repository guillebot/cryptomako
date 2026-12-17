namespace CryptoMako.App;

/// <summary>What the user picks when uploads are still pending at Lock with "Remove from this PC when locked" on.</summary>
public enum LockRemovalChoice
{
    /// <summary>Keep waiting for the uploads.</summary>
    Wait,
    /// <summary>Don't lock: the vault stays unlocked and on this PC.</summary>
    CancelLock,
    /// <summary>Lock, but keep the local copy (as without the setting).</summary>
    LockKeepingOnPc,
}

/// <summary>Why a vault is being locked with removal: a Lock click / tray, or Quit (wording of the prompt).</summary>
public enum LockRemovalPurpose { Lock, Quit }

public enum LockRemovalOutcomeKind { Removed, Cancelled, LockedKeepingOnPc, LockedRemovalFailed }

public sealed record LockRemovalOutcome(LockRemovalOutcomeKind Kind, string? PreservedAt = null, string? Error = null)
{
    public static readonly LockRemovalOutcome Cancelled = new(LockRemovalOutcomeKind.Cancelled);
    public static readonly LockRemovalOutcome LockedKeepingOnPc = new(LockRemovalOutcomeKind.LockedKeepingOnPc);
}

/// <summary>
/// Lock with "Remove from this PC when locked" (macOS 1.2.3 LockRemovalCoordinator parity). UI and
/// Cloud Files free: each step is injected, so the order and the never-drop-data rules are unit-tested.
/// Order: wait for pending uploads while still unlocked → ask if they don't finish → lock the session →
/// remove only this vault's Explorer location (unsynced files moved aside, never dropped) → clear caches.
/// </summary>
public sealed class LockRemovalCoordinator
{
    public required Func<Task<int>> WaitForPendingUploads { get; init; }
    public required Func<int, Task<LockRemovalChoice>> AskWhenPending { get; init; }
    public required Func<Task> LockSession { get; init; }
    /// <summary>Removes this vault's sync root; returns the folder holding preserved unsynced files, if any.</summary>
    public required Func<Task<string?>> RemoveLocation { get; init; }
    public required Func<Task> ClearCaches { get; init; }

    public async Task<LockRemovalOutcome> RunAsync()
    {
        while (true)
        {
            LockProgress.Report("waiting for uploads to finish");
            var pending = await WaitForPendingUploads().ConfigureAwait(false);
            if (pending <= 0) break;
            LockProgress.Report($"waiting for your choice: {pending} change(s) not uploaded yet");
            switch (await AskWhenPending(pending).ConfigureAwait(false))
            {
                case LockRemovalChoice.Wait:
                    continue;
                case LockRemovalChoice.CancelLock:
                    return LockRemovalOutcome.Cancelled;
                case LockRemovalChoice.LockKeepingOnPc:
                    LockProgress.Report("disconnecting Explorer (keeping files on this PC)");
                    await LockSession().ConfigureAwait(false);
                    return LockRemovalOutcome.LockedKeepingOnPc;
            }
        }
        LockProgress.Report("disconnecting Explorer");
        await LockSession().ConfigureAwait(false);
        string? preserved;
        try
        {
            LockProgress.Report("removing cached files from this PC");
            preserved = await RemoveLocation().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new LockRemovalOutcome(LockRemovalOutcomeKind.LockedRemovalFailed, Error: ex.Message);
        }
        await ClearCaches().ConfigureAwait(false);
        return new LockRemovalOutcome(LockRemovalOutcomeKind.Removed, PreservedAt: preserved);
    }
}

public static class LockRemovalPolicy
{
    /// <summary>Bounded wait for in-flight uploads before asking (macOS: 45 s).</summary>
    public static readonly TimeSpan UploadWait = TimeSpan.FromSeconds(45);
    /// <summary>Bounded wait for the sync engine to settle (macOS: 30 s for fileproviderd).</summary>
    public static readonly TimeSpan SyncSettleWait = TimeSpan.FromSeconds(30);

    /// <summary>Launch: a vault that starts locked with the setting on must not leave a local copy behind.</summary>
    public static bool ShouldRemoveAtLaunch(bool removeWhenLocked, bool willAutoUnlock, bool locationPresent) =>
        removeWhenLocked && !willAutoUnlock && locationPresent;

    /// <summary>Quit: only vaults with the setting on are locked and removed; others keep today's behavior.</summary>
    public static bool ShouldLockAtQuit(bool removeWhenLocked, bool isUnlocked, bool locationPresent) =>
        removeWhenLocked && (isUnlocked || locationPresent);

    /// <summary>
    /// Polls <paramref name="pending"/> until it reaches 0 or <paramref name="timeout"/> elapses.
    /// Returns the last pending count.
    /// </summary>
    public static async Task<int> WaitUntilIdleAsync(Func<int> pending, TimeSpan timeout, TimeSpan? poll = null, CancellationToken ct = default)
    {
        var step = poll ?? TimeSpan.FromMilliseconds(250);
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var n = pending();
            if (n <= 0 || DateTime.UtcNow >= deadline) return n;
            await Task.Delay(step, ct).ConfigureAwait(false);
        }
    }
}
