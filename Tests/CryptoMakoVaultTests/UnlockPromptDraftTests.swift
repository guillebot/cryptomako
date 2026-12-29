@testable import CryptoMakoShared
import XCTest

/// 1.2.18: the Unlock prompt closed when the app lost focus and came back empty, so the
/// password and the secret key could not both be copied in from another app.
final class UnlockPromptDraftTests: XCTestCase {
    private let both = UnlockPrerequisites(isLocal: false, connectionComplete: true, hasPassword: false, hasSecretKey: false)
    private let passwordOnly = UnlockPrerequisites(isLocal: false, connectionComplete: true, hasPassword: false, hasSecretKey: true)

    func testTypedValuesSurviveRePresentationForSameVault() {
        var draft = UnlockPromptDraft()
        draft.present(both, vaultID: "v1")
        draft.password = "pw"
        draft.isPresented = false // e.g. the prompt went away while the user switched apps
        draft.present(both, vaultID: "v1")
        XCTAssertTrue(draft.isPresented)
        XCTAssertEqual(draft.password, "pw")
        draft.secretKey = "sk"
        XCTAssertTrue(draft.canSubmit)
    }

    func testCancelClearsAndCloses() {
        var draft = UnlockPromptDraft()
        draft.present(both, vaultID: "v1")
        draft.password = "pw"
        draft.secretKey = "sk"
        draft.cancel()
        XCTAssertFalse(draft.isPresented)
        XCTAssertEqual(draft.password, "")
        XCTAssertEqual(draft.secretKey, "")
    }

    func testDifferentVaultStartsEmpty() {
        var draft = UnlockPromptDraft()
        draft.present(both, vaultID: "v1")
        draft.password = "pw"
        draft.secretKey = "sk"
        draft.present(both, vaultID: "v2")
        XCTAssertEqual(draft.password, "")
        XCTAssertEqual(draft.secretKey, "")
    }

    func testSubmitNeedsEverythingAndKeepsValuesUntilResult() {
        var draft = UnlockPromptDraft()
        draft.present(both, vaultID: "v1")
        draft.password = "pw"
        XCTAssertNil(draft.submit())
        XCTAssertTrue(draft.isPresented)
        draft.secretKey = "sk"
        let typed = draft.submit()
        XCTAssertEqual(typed?.password, "pw")
        XCTAssertEqual(typed?.secretKey, "sk")
        XCTAssertFalse(draft.isPresented)
        XCTAssertEqual(draft.password, "pw")
    }

    func testSuccessClears() {
        var draft = UnlockPromptDraft()
        draft.present(both, vaultID: "v1")
        draft.password = "pw"
        draft.secretKey = "sk"
        _ = draft.submit()
        draft.attemptFinished(reopenWith: nil)
        XCTAssertFalse(draft.isPresented)
        XCTAssertEqual(draft.password, "")
        XCTAssertEqual(draft.secretKey, "")
    }

    func testFailureReopensFilledInWithOnlyWhatIsStillMissing() {
        var draft = UnlockPromptDraft()
        draft.present(both, vaultID: "v1")
        draft.password = "pw"
        draft.secretKey = "sk"
        _ = draft.submit()
        draft.attemptFinished(reopenWith: passwordOnly)
        XCTAssertTrue(draft.isPresented)
        XCTAssertEqual(draft.password, "pw")
        XCTAssertEqual(draft.secretKey, "")
        XCTAssertTrue(draft.needs.needsPassword)
        XCTAssertFalse(draft.needs.needsSecretKey)
    }

    func testFailureNeedingConnectionEditClears() {
        var draft = UnlockPromptDraft()
        draft.present(both, vaultID: "v1")
        draft.password = "pw"
        draft.secretKey = "sk"
        _ = draft.submit()
        draft.attemptFinished(reopenWith: UnlockPrerequisites(isLocal: false, connectionComplete: false, hasPassword: false, hasSecretKey: false))
        XCTAssertFalse(draft.isPresented)
        XCTAssertEqual(draft.password, "")
    }
}
