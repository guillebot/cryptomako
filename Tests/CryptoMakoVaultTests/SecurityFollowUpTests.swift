import CryptoMakoLogging
@testable import CryptoMakoFileProvider
@testable import CryptoMakoS3
@testable import CryptoMakoShared
@testable import CryptoMakoVault
import Security
import XCTest

/// Follow-ups to the 2026-12 security review: M3 (read errors must not hide entries),
/// M4 (no blind overwrite for version "0"), M5 (Keychain update in place), the
/// Makefile run target, and LogRedaction on NSError descriptions.
final class SecurityFollowUpTests: XCTestCase {
    private let password = "correct horse battery"

    private func openVault(_ store: ObjectStore) async throws -> VaultSession {
        let loc = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: "", accessKey: "k")
        _ = try await VaultCreator.create(store: store, location: loc, passphrase: password)
        return try await VaultSession.unlock(location: loc, passphrase: password, store: store)
    }

    private func tempFile(_ text: String) throws -> URL {
        let u = FileManager.default.temporaryDirectory.appendingPathComponent("suf-\(UUID().uuidString)")
        try Data(text.utf8).write(to: u)
        return u
    }

    // MARK: M3

    func testDirC9rReadErrorFailsTheListing() async throws {
        let store = ReadFailStore()
        let s = try await openVault(store)
        _ = try await s.createDirectory(parentDirId: "", cleartextName: "Folder")
        let ok = try await s.list()
        XCTAssertEqual(ok.map(\.cleartextName), ["Folder"])
        store.failRead = { $0.hasSuffix("/dir.c9r") }
        do {
            let v = try await s.list()
            XCTFail("listing must fail, not hide the folder; got \(v.map(\.cleartextName))")
        } catch ObjectStoreError.transport {}
    }

    func testNameC9sReadErrorFailsTheListing() async throws {
        let store = ReadFailStore()
        let s = try await openVault(store)
        let long = String(repeating: "long file name ", count: 15) + ".txt"
        let src = try tempFile("x")
        defer { try? FileManager.default.removeItem(at: src) }
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: long, contentsURL: src)
        let ok = try await s.list()
        XCTAssertEqual(ok.count, 1)
        store.failRead = { $0.hasSuffix("name.c9s") }
        do {
            _ = try await s.list()
            XCTFail("listing must fail when name.c9s cannot be read")
        } catch ObjectStoreError.transport {}
        store.failRead = { $0.hasSuffix("contents.c9r") }
        do {
            _ = try await s.list()
            XCTFail("listing must fail when contents.c9r cannot be checked")
        } catch ObjectStoreError.transport {}
    }

    func testMissingMarkerStillSkipsTheEntry() async throws {
        let store = ReadFailStore()
        let s = try await openVault(store)
        let dir = try await s.createDirectory(parentDirId: "", cleartextName: "Gone")
        store.objects.removeValue(forKey: dir.ciphertextKey)
        let v = try await s.list()
        XCTAssertTrue(v.isEmpty, "a .c9r folder without dir.c9r is not a folder")
    }

    func testObjectExistsSeparatesMissingFromFailed() async throws {
        let store = ReadFailStore()
        let s = try await openVault(store)
        let src = try tempFile("y")
        defer { try? FileManager.default.removeItem(at: src) }
        let node = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "a.txt", contentsURL: src)
        let present = try await s.objectExists(key: node.ciphertextKey)
        XCTAssertTrue(present)
        let missing = try await s.objectExists(key: "d/XX/none.c9r")
        XCTAssertFalse(missing)
        store.failRead = { _ in true }
        do {
            _ = try await s.objectExists(key: node.ciphertextKey)
            XCTFail("a failed HEAD must throw")
        } catch ObjectStoreError.transport {}
    }

    // MARK: M4

    func testEditConditionUsesIfMatchForARealVersion() async throws {
        let c = try await FileProviderExtension.contentEditCondition(baseVersion: "abc123") {
            XCTFail("no remote check needed")
            return true
        }
        XCTAssertEqual(c, .ifMatch("abc123"))
    }

    func testEditConditionForVersionZero() async throws {
        let missing = try await FileProviderExtension.contentEditCondition(baseVersion: "0") { false }
        XCTAssertEqual(missing, .ifNoneMatch)
        let empty = try await FileProviderExtension.contentEditCondition(baseVersion: " ") { false }
        XCTAssertEqual(empty, .ifNoneMatch)
        do {
            _ = try await FileProviderExtension.contentEditCondition(baseVersion: "0") { true }
            XCTFail("an existing object must be a conflict, not an overwrite")
        } catch VaultError.conflict {}
        do {
            _ = try await FileProviderExtension.contentEditCondition(baseVersion: "0") {
                throw ObjectStoreError.transport("HEAD timed out")
            }
            XCTFail("a failed check must not fall back to overwriting")
        } catch ObjectStoreError.transport {}
    }

    func testIfNoneMatchNeverOverwritesAnExistingFile() async throws {
        let store = ReadFailStore()
        let s = try await openVault(store)
        let first = try tempFile("server copy")
        let second = try tempFile("local edit")
        defer {
            try? FileManager.default.removeItem(at: first)
            try? FileManager.default.removeItem(at: second)
        }
        let node = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "doc.txt", contentsURL: first)
        let before = store.objects[node.ciphertextKey]
        do {
            _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "doc.txt", contentsURL: second, existing: node, condition: .ifNoneMatch)
            XCTFail("If-None-Match on an existing file must fail")
        } catch {}
        XCTAssertEqual(store.objects[node.ciphertextKey], before, "server copy unchanged")
    }

    // MARK: M5

    private final class FakeKeychain: @unchecked Sendable {
        let lock = NSLock()
        var calls: [(op: String, dataProtection: Bool)] = []
        var updateResults: [OSStatus] = []
        var addResult: OSStatus = errSecSuccess

        func record(_ op: String, _ q: [String: Any]) {
            lock.withLock { calls.append((op, (q[kSecUseDataProtectionKeychain as String] as? Bool) == true)) }
        }

        var ops: CredentialStore.KeychainOps {
            CredentialStore.KeychainOps(
                add: { q in self.record("add", q); return self.lock.withLock { self.addResult } },
                update: { q, _ in
                    self.record("update", q)
                    return self.lock.withLock { self.updateResults.isEmpty ? errSecSuccess : self.updateResults.removeFirst() }
                },
                delete: { q in self.record("delete", q); return errSecSuccess }
            )
        }
    }

    func testKeychainSaveUpdatesInPlace() throws {
        let k = FakeKeychain()
        try CredentialStore.save("v2", account: "a", useAccessGroup: false, ops: k.ops)
        XCTAssertEqual(k.calls.first?.op, "update")
        XCTAssertFalse(k.calls.contains { $0.op == "add" })
        XCTAssertFalse(k.calls.contains { $0.op == "delete" && $0.dataProtection }, "the stored item is never deleted")
    }

    func testKeychainSaveAddsOnlyWhenMissing() throws {
        let k = FakeKeychain()
        k.updateResults = [errSecItemNotFound]
        try CredentialStore.save("v1", account: "a", useAccessGroup: false, ops: k.ops)
        XCTAssertEqual(Array(k.calls.prefix(2).map(\.op)), ["update", "add"])
        XCTAssertFalse(k.calls.contains { $0.op == "delete" && $0.dataProtection })

        let race = FakeKeychain()
        race.updateResults = [errSecItemNotFound, errSecSuccess]
        race.addResult = errSecDuplicateItem
        try CredentialStore.save("v1", account: "a", useAccessGroup: false, ops: race.ops)
        XCTAssertEqual(Array(race.calls.prefix(3).map(\.op)), ["update", "add", "update"])
    }

    func testKeychainSaveFailureDeletesNothing() {
        let k = FakeKeychain()
        k.updateResults = [errSecInteractionNotAllowed]
        XCTAssertThrowsError(try CredentialStore.save("v", account: "a", useAccessGroup: false, ops: k.ops))
        XCTAssertEqual(k.calls.map(\.op), ["update"], "no add and no delete after a failed update")
    }

    // MARK: Makefile

    func testMakefileRunTargetBuildsTheXcodeApp() throws {
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        let makefile = try String(contentsOf: root.appendingPathComponent("Makefile"), encoding: .utf8)
        XCTAssertFalse(makefile.contains("swift run CryptoMako"), "CryptoMakoApp is not a SwiftPM target")
        let run = try XCTUnwrap(makefile.components(separatedBy: "\nrun:\n").dropFirst().first)
        XCTAssertTrue(run.contains("xcodebuild"))
        XCTAssertTrue(run.contains("-scheme CryptoMako"))
    }

    // MARK: LogRedaction

    func testDescribeDoesNotLeakAQuotedNameFromAnNSError() {
        let underlying = NSError(domain: NSPOSIXErrorDomain, code: 2, userInfo: [
            NSLocalizedDescriptionKey: "open(\"/Users/guille/Private/salary review.xlsx\") failed",
        ])
        let error = NSError(domain: NSCocoaErrorDomain, code: 260, userInfo: [
            NSLocalizedDescriptionKey: "The file \"my secret plan.txt\" couldn't be opened because there is no such file.",
            NSUnderlyingErrorKey: underlying,
        ])
        // The old String(describing:) form wrapped this in quotes and leaked the name.
        XCTAssertTrue(String(describing: error).contains("secret plan"))
        let out = LogRedaction.describe(error)
        for leak in ["secret", "plan.txt", "salary", "guille", "Private"] {
            XCTAssertFalse(out.contains(leak), "\(out) leaks \(leak)")
        }
        XCTAssertTrue(out.contains("NSCocoaErrorDomain 260"), out)
        XCTAssertTrue(out.contains("underlying [NSPOSIXErrorDomain 2]"), out)
        XCTAssertTrue(out.contains("couldn't be opened"), out)
    }

    func testDescribeUsesLocalizedErrorText() {
        struct Named: LocalizedError {
            var errorDescription: String? { "cannot upload \"tax 2026.pdf\" to /Volumes/USB/x" }
        }
        let out = LogRedaction.describe(Named())
        XCTAssertFalse(out.contains("tax 2026"), out)
        XCTAssertFalse(out.contains("Volumes"), out)
        XCTAssertTrue(out.contains("cannot upload"), out)
    }
}

/// In-memory store whose GET and HEAD fail with a transport error for chosen keys.
final class ReadFailStore: ObjectStore, @unchecked Sendable {
    private let inner = InMemoryStore(objects: [:])
    private let lock = NSLock()
    private var _failRead: @Sendable (String) -> Bool = { _ in false }
    var failRead: @Sendable (String) -> Bool {
        get { lock.withLock { _failRead } }
        set { lock.withLock { _failRead = newValue } }
    }
    var objects: [String: Data] {
        get { inner.objects }
        set { inner.objects = newValue }
    }

    func getObject(key: String) async throws -> Data {
        if failRead(key) { throw ObjectStoreError.transport("injected GET failure") }
        return try await inner.getObject(key: key)
    }
    func getObject(key: String, to fileURL: URL) async throws {
        if failRead(key) { throw ObjectStoreError.transport("injected GET failure") }
        try await inner.getObject(key: key, to: fileURL)
    }
    func headObject(key: String) async throws -> ListedObject {
        if failRead(key) { throw ObjectStoreError.transport("injected HEAD failure") }
        return try await inner.headObject(key: key)
    }
    func listImmediate(prefix: String) async throws -> PrefixListing { try await inner.listImmediate(prefix: prefix) }
    func putObject(key: String, data: Data) async throws { try await inner.putObject(key: key, data: data) }
    func putObject(key: String, from fileURL: URL) async throws { try await inner.putObject(key: key, data: try Data(contentsOf: fileURL)) }
    func deleteObject(key: String) async throws { try await inner.deleteObject(key: key) }
}
