import XCTest
@testable import CryptoMakoShared

final class VaultEditorDraftTests: XCTestCase {
    private var suite: String!
    private var store: VaultEditorDraftStore!

    override func setUp() {
        suite = "cm-draft-tests-\(UUID().uuidString)"
        store = VaultEditorDraftStore(suiteName: suite)
    }

    override func tearDown() {
        UserDefaults(suiteName: suite)?.removePersistentDomain(forName: suite)
    }

    private func sample() -> VaultEditorDraft {
        var s = VaultSettings()
        s.storageMode = .s3
        s.endpoint = "https://s3.example.com"
        s.region = "eu-west-1"
        s.bucket = "photos"
        s.prefix = "vault/"
        s.accessKey = "AKIDEXAMPLE"
        s.autoReconnect = true
        return VaultEditorDraft(settings: s, name: "Photos", nameEdited: true, unlockNow: false)
    }

    func testRoundTripAndClearPerSheet() {
        XCTAssertNil(store.load(vaultID: nil))
        store.save(sample(), vaultID: nil)
        store.save(VaultEditorDraft(settings: VaultSettings(), name: "Other"), vaultID: "V1")
        XCTAssertEqual(store.load(vaultID: nil), sample())
        XCTAssertEqual(store.load(vaultID: "V1")?.name, "Other")
        store.clear(vaultID: nil)
        XCTAssertNil(store.load(vaultID: nil))
        XCTAssertNotNil(store.load(vaultID: "V1"))
    }

    func testDraftNeverContainsSecrets() throws {
        let data = try JSONEncoder().encode(sample())
        let json = try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
        let keys = Set(json.keys).union((json["settings"] as? [String: Any])?.keys ?? [:].keys)
        for forbidden in ["secretKey", "password", "confirmPassword", "secret"] {
            XCTAssertFalse(keys.contains(forbidden), "draft must not carry \(forbidden)")
        }
    }

    @MainActor
    func testSecretsAreMemoryOnlyAndClearable() {
        let secrets = VaultEditorSecrets()
        var v = VaultEditorSecrets.Values()
        v.secretKey = "sk"
        v.password = "pw-not-printed"
        secrets.set(v, vaultID: nil)
        XCTAssertEqual(secrets.get(vaultID: nil), v)
        XCTAssertTrue(secrets.get(vaultID: "V1").isEmpty)
        secrets.clear(vaultID: nil)
        XCTAssertTrue(secrets.get(vaultID: nil).isEmpty)
        // Nothing reached defaults.
        XCTAssertNil(store.load(vaultID: nil))
        let leaked = UserDefaults.standard.dictionaryRepresentation().values.contains { "\($0)".contains("pw-not-printed") }
        XCTAssertFalse(leaked)
    }

    func testContentStaysMountedWhileASheetIsAttached() {
        // Covered by another app, sheet open: keep the tree (and the sheet's input).
        XCTAssertTrue(MainWindowContentPolicy.keepsContent(isVisible: true, occludedVisible: false, hasSheet: true))
        XCTAssertTrue(MainWindowContentPolicy.keepsContent(isVisible: false, occludedVisible: false, hasSheet: true))
        // No sheet: unchanged behavior.
        XCTAssertFalse(MainWindowContentPolicy.keepsContent(isVisible: true, occludedVisible: false, hasSheet: false))
        XCTAssertFalse(MainWindowContentPolicy.keepsContent(isVisible: false, occludedVisible: true, hasSheet: false))
        XCTAssertTrue(MainWindowContentPolicy.keepsContent(isVisible: true, occludedVisible: true, hasSheet: false))
    }
}
