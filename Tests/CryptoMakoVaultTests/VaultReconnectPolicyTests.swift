import CryptoMakoShared
import XCTest

final class VaultReconnectPolicyTests: XCTestCase {
    func testOnlineLaunchTriggersOnceAndDoesNotSpamOnAuthFailure() {
        var state = VaultReconnectState(initialAutoUnlockPending: true)

        let first = state.recordProbe(
            reachable: true,
            autoReconnect: true,
            userWantsUnlocked: true,
            isUnlocked: false,
            isBusy: false
        )
        XCTAssertEqual(first, .unlock(reason: "launch"))

        // Suppose unlock failed due to bad password; subsequent healthy probes must not spam.
        let second = state.recordProbe(
            reachable: true,
            autoReconnect: true,
            userWantsUnlocked: true,
            isUnlocked: false,
            isBusy: false
        )
        XCTAssertEqual(second, .none)
    }

    func testOfflineLaunchSkipsLaunchUnlockAndReconnectsWhenNetworkReturns() {
        var state = VaultReconnectState(initialAutoUnlockPending: true)

        let offline = state.recordProbe(
            reachable: false,
            autoReconnect: true,
            userWantsUnlocked: true,
            isUnlocked: false,
            isBusy: false
        )
        XCTAssertEqual(offline, .none)
        XCTAssertFalse(state.initialAutoUnlockPending)

        let restored = state.recordProbe(
            reachable: true,
            autoReconnect: true,
            userWantsUnlocked: true,
            isUnlocked: false,
            isBusy: false
        )
        XCTAssertEqual(restored, .unlock(reason: "reconnect"))
    }

    func testConnectivityRestoredWhileBusyDefersReconnectUntilBusyClears() {
        var state = VaultReconnectState(initialAutoUnlockPending: false)

        // Probe sees offline while an unlock is in flight.
        XCTAssertEqual(
            state.recordProbe(
                reachable: false,
                autoReconnect: true,
                userWantsUnlocked: true,
                isUnlocked: false,
                isBusy: true
            ),
            .none
        )

        // Network returns while the earlier unlock is still unwinding (isBusy == true).
        XCTAssertEqual(
            state.recordProbe(
                reachable: true,
                autoReconnect: true,
                userWantsUnlocked: true,
                isUnlocked: false,
                isBusy: true
            ),
            .none
        )
        XCTAssertTrue(state.pendingReconnectRetry)

        // As soon as unlock() finishes and clears busy, consumePendingRetryIfReady fires reconnect.
        XCTAssertEqual(
            state.consumePendingRetryIfReady(
                autoReconnect: true,
                userWantsUnlocked: true,
                isUnlocked: false,
                isBusy: false
            ),
            .unlock(reason: "reconnect")
        )
        XCTAssertFalse(state.pendingReconnectRetry)

        // Subsequent probes do not loop if that reconnect attempt fails for a non-network reason.
        XCTAssertEqual(
            state.recordProbe(
                reachable: true,
                autoReconnect: true,
                userWantsUnlocked: true,
                isUnlocked: false,
                isBusy: false
            ),
            .none
        )
    }

    func testUserLockClearsPendingReconnectRetry() {
        var state = VaultReconnectState()
        _ = state.recordProbe(reachable: false, autoReconnect: true, userWantsUnlocked: true, isUnlocked: false, isBusy: true)
        _ = state.recordProbe(reachable: true, autoReconnect: true, userWantsUnlocked: true, isUnlocked: false, isBusy: true)
        XCTAssertTrue(state.pendingReconnectRetry)

        state.markLockedByUser()
        XCTAssertFalse(state.pendingReconnectRetry)
        XCTAssertEqual(
            state.consumePendingRetryIfReady(autoReconnect: true, userWantsUnlocked: false, isUnlocked: false, isBusy: false),
            .none
        )
    }

    func testAutoReconnectDisabledNeverUnlocks() {
        var state = VaultReconnectState(initialAutoUnlockPending: true)
        XCTAssertEqual(
            state.recordProbe(reachable: false, autoReconnect: false, userWantsUnlocked: true, isUnlocked: false, isBusy: false),
            .none
        )
        XCTAssertEqual(
            state.recordProbe(reachable: true, autoReconnect: false, userWantsUnlocked: true, isUnlocked: false, isBusy: false),
            .none
        )
    }
}
