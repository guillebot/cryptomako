import Foundation

/// What the user picks when uploads are still pending at Lock with
/// "Remove from Mac when locked" on.
public enum LockRemovalChoice: Equatable, Sendable {
    /// Keep waiting for the uploads.
    case wait
    /// Don't lock: the vault stays unlocked and on this Mac.
    case cancelLock
    /// Lock, but only disconnect (as without the setting): pending changes stay on this
    /// Mac and upload after the next Unlock.
    case lockKeepingOnMac
}

public enum LockRemovalOutcome: Equatable, Sendable {
    /// Domain removed. `preservedAt` is where macOS put changes that had not been uploaded
    /// (`.preserveDirtyUserData`), nil when there were none.
    case removed(preservedAt: URL?)
    /// The user cancelled; nothing was locked or removed.
    case cancelled
    /// Locked and disconnected only, by the user's choice.
    case lockedKeepingOnMac
    /// Locked, but removing the domain failed; the caller disconnects instead.
    case lockedRemovalFailed(String)
}

/// Lock with "Remove from Mac when locked". AppKit / FileProvider free: each step is
/// injected, so the order and the never-drop-data rules are unit-tested with mocks.
///
/// Order: wait for pending uploads while the vault is still unlocked (once locked, the
/// extension refuses uploads) → ask if they don't finish → lock the session → remove only
/// this vault's domain, preserving any dirty user data → clear this vault's caches.
public struct LockRemovalCoordinator: Sendable {
    /// Waits (bounded) for this vault's uploads and for fileproviderd to settle.
    /// Returns how many changes are still pending; 0 = safe to remove.
    public var waitForPendingUploads: @Sendable () async -> Int
    /// Asks the user what to do with `pending` changes still in flight.
    public var askWhenPending: @Sendable (_ pending: Int) async -> LockRemovalChoice
    /// Marks the vault locked and drops its session (the part of Lock that is not Finder).
    public var lockSession: @Sendable () async -> Void
    /// Removes this vault's domain; returns the preserved-data URL, if any.
    public var removeDomain: @Sendable () async throws -> URL?
    /// Clears this vault's app-side caches (decrypted metadata, directory ids).
    public var clearCaches: @Sendable () async -> Void

    public init(
        waitForPendingUploads: @escaping @Sendable () async -> Int,
        askWhenPending: @escaping @Sendable (_ pending: Int) async -> LockRemovalChoice,
        lockSession: @escaping @Sendable () async -> Void,
        removeDomain: @escaping @Sendable () async throws -> URL?,
        clearCaches: @escaping @Sendable () async -> Void
    ) {
        self.waitForPendingUploads = waitForPendingUploads
        self.askWhenPending = askWhenPending
        self.lockSession = lockSession
        self.removeDomain = removeDomain
        self.clearCaches = clearCaches
    }

    public func run() async -> LockRemovalOutcome {
        while true {
            let pending = await waitForPendingUploads()
            if pending <= 0 { break }
            switch await askWhenPending(pending) {
            case .wait:
                continue
            case .cancelLock:
                return .cancelled
            case .lockKeepingOnMac:
                await lockSession()
                return .lockedKeepingOnMac
            }
        }
        await lockSession()
        let preserved: URL?
        do {
            preserved = try await removeDomain()
        } catch {
            return .lockedRemovalFailed(error.localizedDescription)
        }
        await clearCaches()
        return .removed(preservedAt: preserved)
    }
}

/// Launch rule: a vault that starts locked with the setting on must not leave a Finder
/// location registered (e.g. the app quit or crashed before removal finished).
public enum LockRemovalLaunchPolicy {
    public static func shouldRemoveDomainAtLaunch(
        removeFromMacWhenLocked: Bool,
        willAutoUnlock: Bool,
        domainRegistered: Bool
    ) -> Bool {
        removeFromMacWhenLocked && !willAutoUnlock && domainRegistered
    }

    /// Quit rule: only vaults with the setting on are locked at quit (others keep 1.2.2
    /// behavior and are simply left as they are).
    public static func shouldLockAtQuit(removeFromMacWhenLocked: Bool, isUnlocked: Bool, domainRegistered: Bool) -> Bool {
        removeFromMacWhenLocked && (isUnlocked || domainRegistered)
    }
}

/// Whether the folder macOS returned from `.preserveDirtyUserData` actually holds files.
public enum PreservedUserData {
    public static func hasContent(at url: URL?, fileManager: FileManager = .default) -> Bool {
        guard let url,
              let items = try? fileManager.contentsOfDirectory(at: url, includingPropertiesForKeys: nil, options: [])
        else { return false }
        return items.contains { $0.lastPathComponent != ".DS_Store" }
    }
}
