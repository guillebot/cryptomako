@testable import CryptoMakoShared
import XCTest

/// 1.2.16: Unlock did nothing when the Keychain had lost both the vault password and the
/// S3 secret key (1.2.15 bug). The popover must ask for the secret key too.
final class UnlockPrerequisitesTests: XCTestCase {
    func testS3VaultMissingPasswordAndSecretKeyPromptsForBoth() {
        let pre = UnlockPrerequisites(isLocal: false, connectionComplete: true, hasPassword: false, hasSecretKey: false)
        XCTAssertFalse(pre.isReady)
        XCTAssertTrue(pre.needsPassword)
        XCTAssertTrue(pre.needsSecretKey)
        XCTAssertFalse(pre.needsConnectionEdit)
        XCTAssertTrue(pre.canPromptInline)
        // The 1.2.16 bug: only a password was collected, which can never unlock.
        XCTAssertFalse(pre.canSubmit(typedPassword: "pw", typedSecretKey: ""))
        XCTAssertTrue(pre.canSubmit(typedPassword: "pw", typedSecretKey: "sk"))
    }

    func testS3VaultWithSavedPasswordButMissingSecretKeyStillPrompts() {
        let pre = UnlockPrerequisites(isLocal: false, connectionComplete: true, hasPassword: true, hasSecretKey: false)
        XCTAssertFalse(pre.isReady)
        XCTAssertFalse(pre.needsPassword)
        XCTAssertTrue(pre.needsSecretKey)
        XCTAssertTrue(pre.canPromptInline)
        XCTAssertTrue(pre.canSubmit(typedPassword: "", typedSecretKey: "sk"))
    }

    func testS3VaultMissingOnlyPasswordPromptsForPasswordOnly() {
        let pre = UnlockPrerequisites(isLocal: false, connectionComplete: true, hasPassword: false, hasSecretKey: true)
        XCTAssertTrue(pre.needsPassword)
        XCTAssertFalse(pre.needsSecretKey)
        XCTAssertTrue(pre.canSubmit(typedPassword: "pw", typedSecretKey: ""))
        XCTAssertFalse(pre.canSubmit(typedPassword: "", typedSecretKey: ""))
    }

    func testLocalVaultNeverNeedsSecretKeyOrConnection() {
        let pre = UnlockPrerequisites(isLocal: true, connectionComplete: false, hasPassword: false, hasSecretKey: false)
        XCTAssertTrue(pre.needsPassword)
        XCTAssertFalse(pre.needsSecretKey)
        XCTAssertFalse(pre.needsConnectionEdit)
        XCTAssertTrue(pre.canPromptInline)
        XCTAssertTrue(UnlockPrerequisites(isLocal: true, connectionComplete: false, hasPassword: true, hasSecretKey: false).isReady)
    }

    func testIncompleteConnectionGoesToEditNotPopover() {
        let pre = UnlockPrerequisites(isLocal: false, connectionComplete: false, hasPassword: false, hasSecretKey: false)
        XCTAssertTrue(pre.needsConnectionEdit)
        XCTAssertFalse(pre.canPromptInline)
        XCTAssertFalse(pre.canSubmit(typedPassword: "pw", typedSecretKey: "sk"))
    }

    func testEverythingSavedIsReady() {
        let pre = UnlockPrerequisites(isLocal: false, connectionComplete: true, hasPassword: true, hasSecretKey: true)
        XCTAssertTrue(pre.isReady)
        XCTAssertFalse(pre.canPromptInline)
    }
}
