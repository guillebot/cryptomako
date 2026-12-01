import CryptoMakoShared
import XCTest

final class BackupStartGateTests: XCTestCase {
    func testReadyReturnsNil() {
        XCTAssertNil(BackupStartGate.disabledReason(isUnlocked: true, hasSources: true, isRunning: false, isSyncMode: false))
    }

    func testRunningWinsOverEverything() {
        let reason = BackupStartGate.disabledReason(isUnlocked: false, hasSources: false, isRunning: true, isSyncMode: false)
        XCTAssertEqual(reason, "A Backup is already running. Progress is under Last transfer above; use Cancel to stop it.")
    }

    func testLockedVault() {
        let reason = BackupStartGate.disabledReason(isUnlocked: false, hasSources: true, isRunning: false, isSyncMode: false)
        XCTAssertEqual(reason, "Unlock the vault (Vault tab) to start a Backup.")
    }

    func testNoSourcesUsesSyncVerbInSyncMode() {
        let reason = BackupStartGate.disabledReason(isUnlocked: true, hasSources: false, isRunning: false, isSyncMode: true)
        XCTAssertEqual(reason, "Add a folder or SMB share to start a Sync.")
    }

    func testStartFailedMessage() {
        XCTAssertEqual(
            BackupStartGate.startFailedMessage("  SMB share is not reachable. ", isSyncMode: false),
            "Backup did not start: SMB share is not reachable."
        )
        XCTAssertEqual(BackupStartGate.startFailedMessage("", isSyncMode: true), "Sync did not start.")
    }
}
