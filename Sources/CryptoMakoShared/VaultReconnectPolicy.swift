import Foundation

/// Pure state machine for S3 endpoint reachability and auto-reconnect.
///
/// Prevents two failure modes during offline launch → reconnect:
/// 1. Firing a launch auto-unlock before the initial reachability probe finishes
///    (which can park `unlockInFlight`/`busy` on a long URLSession timeout).
/// 2. Dropping the `false -> true` reachability edge when connectivity returns
///    while an earlier unlock is still unwinding (`isBusy == true`), leaving the
///    vault stuck locked/errored until manual intervention.
///
/// Does not retry on repeated `true -> true` probes when `pendingReconnectRetry`
/// is false, so non-network failures (bad password, 403, missing credentials)
/// never trigger a 20 s retry loop.
public struct VaultReconnectState: Equatable, Sendable {
    public enum Action: Equatable, Sendable {
        case none
        case unlock(reason: String)
    }

    public private(set) var lastReachable: Bool?
    public private(set) var pendingReconnectRetry: Bool
    public var initialAutoUnlockPending: Bool

    public init(initialAutoUnlockPending: Bool = false) {
        self.lastReachable = nil
        self.pendingReconnectRetry = false
        self.initialAutoUnlockPending = initialAutoUnlockPending
    }

    public mutating func resetForLocalMode() {
        lastReachable = nil
        pendingReconnectRetry = false
        initialAutoUnlockPending = false
    }

    public mutating func markUnlocked() {
        pendingReconnectRetry = false
        initialAutoUnlockPending = false
    }

    public mutating func markLockedByUser() {
        pendingReconnectRetry = false
        initialAutoUnlockPending = false
    }

    /// Record a reachability probe result and decide whether to auto-unlock now.
    public mutating func recordProbe(
        reachable: Bool,
        autoReconnect: Bool,
        userWantsUnlocked: Bool,
        isUnlocked: Bool,
        isBusy: Bool
    ) -> Action {
        let previous = lastReachable
        lastReachable = reachable

        guard reachable else {
            // Offline at launch: do not fire a doomed launch unlock; wait for reconnect.
            initialAutoUnlockPending = false
            return .none
        }

        if isUnlocked {
            pendingReconnectRetry = false
            initialAutoUnlockPending = false
            return .none
        }

        guard autoReconnect && userWantsUnlocked else {
            pendingReconnectRetry = false
            initialAutoUnlockPending = false
            return .none
        }

        let recoveredFromOffline = (previous == false)
        if isBusy {
            // Preserve the reconnect/initial edge so it fires as soon as busy clears.
            if recoveredFromOffline || initialAutoUnlockPending {
                pendingReconnectRetry = true
            }
            initialAutoUnlockPending = false
            return .none
        }

        if recoveredFromOffline || pendingReconnectRetry {
            pendingReconnectRetry = false
            initialAutoUnlockPending = false
            return .unlock(reason: "reconnect")
        }

        if initialAutoUnlockPending {
            initialAutoUnlockPending = false
            return .unlock(reason: "launch")
        }

        return .none
    }

    /// Call right after `unlock()` clears `busy` so a reconnect edge observed while
    /// `busy == true` fires immediately instead of waiting for the next 20 s probe.
    public mutating func consumePendingRetryIfReady(
        autoReconnect: Bool,
        userWantsUnlocked: Bool,
        isUnlocked: Bool,
        isBusy: Bool
    ) -> Action {
        if isUnlocked || !autoReconnect || !userWantsUnlocked {
            pendingReconnectRetry = false
            return .none
        }
        guard pendingReconnectRetry, lastReachable == true, !isBusy else {
            return .none
        }
        pendingReconnectRetry = false
        return .unlock(reason: "reconnect")
    }
}
