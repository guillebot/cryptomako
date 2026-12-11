import CryptoMakoS3
import CryptoMakoShared
import CryptoMakoVault
import CryptomatorCryptoLib
import XCTest

/// 1.0.23 security review fixes: name rules, scrypt bounds, lock gate, FUSE temps.
final class SecurityHardeningTests: XCTestCase {
    // MARK: - Name rules

    func testNameRulesRejectUnsafeNames() {
        XCTAssertEqual(VaultName.problem(""), .empty)
        XCTAssertEqual(VaultName.problem("."), .dotOrDotDot)
        XCTAssertEqual(VaultName.problem(".."), .dotOrDotDot)
        XCTAssertEqual(VaultName.problem("a/b"), .containsSlash)
        XCTAssertEqual(VaultName.problem("/"), .containsSlash)
        XCTAssertEqual(VaultName.problem("a\u{0}b"), .containsControlCharacter)
        XCTAssertEqual(VaultName.problem("Icon\r"), .containsControlCharacter)
        XCTAssertEqual(VaultName.problem("tab\there"), .containsControlCharacter)
        XCTAssertEqual(VaultName.problem("del\u{7F}"), .containsControlCharacter)
        XCTAssertEqual(VaultName.problem("c1\u{85}"), .containsControlCharacter)
    }

    func testNameRulesAllowNormalNames() {
        for ok in ["hello.txt", "...", ".hidden", "a..b", "café résumé.txt", "back\\slash", "colon:name", "q?*<>|\"", "emoji 🦈"] {
            XCTAssertNil(VaultName.problem(ok), ok)
        }
    }

    func testWritesRefuseInvalidNames() async throws {
        let (root, session) = try await makeVault()
        defer { try? FileManager.default.removeItem(at: root) }
        let clear = root.appendingPathComponent("payload.txt")
        try Data("x".utf8).write(to: clear)
        for bad in ["..", ".", "a\u{0}b", "Icon\r", "a/b"] {
            do {
                _ = try await session.createOrOverwriteFile(parentDirId: "", cleartextName: bad, contentsURL: clear)
                XCTFail("file \(bad.debugDescription) should be refused")
            } catch VaultError.invalidName {
            } catch {
                XCTFail("unexpected \(error) for \(bad.debugDescription)")
            }
            do {
                _ = try await session.createDirectory(parentDirId: "", cleartextName: bad)
                XCTFail("dir \(bad.debugDescription) should be refused")
            } catch VaultError.invalidName {
            } catch {
                XCTFail("unexpected \(error) for \(bad.debugDescription)")
            }
        }
    }

    /// Someone with the vault key can encrypt "..": it must never be listed.
    func testListingDropsKeyHolderForgedUnsafeNames() async throws {
        let passphrase = "test-passphrase-names"
        let (root, session) = try await makeVault(passphrase: passphrase)
        defer { try? FileManager.default.removeItem(at: root) }

        let masterData = try Data(contentsOf: root.appendingPathComponent("masterkey.cryptomator"))
        let masterkey = try MasterkeyFile.withContentFromData(data: masterData).unlock(passphrase: passphrase)
        let cryptor = Cryptor(masterkey: masterkey, scheme: .sivGcm)
        let rootDir = try XCTUnwrap(rootDirectoryFolder(in: root))
        let template = try XCTUnwrap(
            FileManager.default.contentsOfDirectory(at: rootDir, includingPropertiesForKeys: nil)
                .first { $0.pathExtension == "c9r" && !$0.hasDirectoryPath && $0.lastPathComponent != "dirid.c9r" }
        )
        for bad in ["..", ".", "evil\u{1}name", "Icon\r"] {
            let enc = try cryptor.encryptFileName(bad, dirId: Data()) + ".c9r"
            try FileManager.default.copyItem(at: template, to: rootDir.appendingPathComponent(enc))
        }
        let names = try await session.list(dirId: "").map(\.cleartextName)
        XCTAssertFalse(names.isEmpty)
        for name in names {
            XCTAssertTrue(VaultName.isValid(name), "listed unsafe name \(name.debugDescription)")
        }
        XCTAssertTrue(names.contains("hello.txt"))
    }

    // MARK: - scrypt bounds

    func testScryptPolicyBounds() throws {
        XCTAssertNoThrow(try ScryptPolicy.check(costParam: 32768, blockSize: 8))
        XCTAssertNoThrow(try ScryptPolicy.check(costParam: 1 << 20, blockSize: 16))
        XCTAssertThrowsError(try ScryptPolicy.check(costParam: 1 << 21, blockSize: 8))
        XCTAssertThrowsError(try ScryptPolicy.check(costParam: 32768, blockSize: 17))
        XCTAssertThrowsError(try ScryptPolicy.check(costParam: 0, blockSize: 8))
        XCTAssertThrowsError(try ScryptPolicy.check(costParam: -32768, blockSize: 8))
        XCTAssertThrowsError(try ScryptPolicy.check(costParam: 30000, blockSize: 8))
        XCTAssertThrowsError(try ScryptPolicy.check(costParam: 32768, blockSize: 0))
    }

    func testUnlockRefusesOversizedScryptBeforeDerivingKeys() async throws {
        for (n, r) in [(1 << 21, 8), (1 << 15, 32)] {
            let passphrase = "test-passphrase-scrypt"
            let root = FileManager.default.temporaryDirectory
                .appendingPathComponent("cryptomako-scrypt-\(UUID().uuidString)", isDirectory: true)
            defer { try? FileManager.default.removeItem(at: root) }
            try VaultFixture.create(at: root, passphrase: passphrase)
            let mkURL = root.appendingPathComponent("masterkey.cryptomator")
            var json = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: mkURL)) as? [String: Any])
            json["scryptCostParam"] = n
            json["scryptBlockSize"] = r
            try JSONSerialization.data(withJSONObject: json).write(to: mkURL)
            do {
                _ = try await VaultSession.unlock(location: .local(prefix: ""), passphrase: passphrase, store: DirectoryObjectStore(root: root))
                XCTFail("unlock should refuse N=\(n) r=\(r)")
            } catch VaultError.unsafeKeyDerivation {
            } catch {
                XCTFail("unexpected \(error)")
            }
        }
    }

    // MARK: - Lock gate (app ↔ File Provider extension)

    func testLockGateFailsClosed() {
        XCTAssertFalse(VaultLockState.extensionMayServe(nil), "missing file means locked")
        XCTAssertFalse(VaultLockState.extensionMayServe(.lockedNow()))
        XCTAssertFalse(VaultLockState.extensionMayServe(VaultLockState(locked: false, token: "")))
        XCTAssertTrue(VaultLockState.extensionMayServe(.unlockedNow()))
    }

    func testCachedExtensionSessionInvalidAfterLockUnlockCycle() {
        let first = VaultLockState.unlockedNow()
        XCTAssertTrue(VaultLockState.cachedSessionValid(cachedToken: first.token, current: first))
        XCTAssertFalse(VaultLockState.cachedSessionValid(cachedToken: first.token, current: .lockedNow()))
        let second = VaultLockState.unlockedNow()
        XCTAssertNotEqual(first.token, second.token)
        XCTAssertFalse(VaultLockState.cachedSessionValid(cachedToken: first.token, current: second))
        XCTAssertFalse(VaultLockState.cachedSessionValid(cachedToken: nil, current: second))
    }

    func testLockStatePersistsOwnerOnlyAndRoundTrips() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("cm-lock-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let url = dir.appendingPathComponent("vault-lock-state.json")

        XCTAssertNil(VaultLockState.load(from: url))
        let unlocked = try XCTUnwrap(VaultLockState.markUnlocked(at: url))
        XCTAssertEqual(VaultLockState.load(from: url)?.token, unlocked.token)
        XCTAssertTrue(VaultLockState.extensionMayServe(VaultLockState.load(from: url)))
        let mode = try XCTUnwrap(FileManager.default.attributesOfItem(atPath: url.path)[.posixPermissions] as? NSNumber)
        XCTAssertEqual(mode.intValue & 0o777, 0o600)

        XCTAssertTrue(VaultLockState.markLocked(at: url))
        XCTAssertFalse(VaultLockState.extensionMayServe(VaultLockState.load(from: url)))

        try Data("garbage".utf8).write(to: url)
        XCTAssertFalse(VaultLockState.extensionMayServe(VaultLockState.load(from: url)), "unreadable means locked")
    }

    func testMarkLockedRemovesStaleUnlockedFileWhenWriteFails() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("cm-lock-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        // A directory at the path makes the atomic write fail.
        let url = dir.appendingPathComponent("vault-lock-state.json")
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        _ = VaultLockState.markLocked(at: url)
        XCTAssertFalse(VaultLockState.extensionMayServe(VaultLockState.load(from: url)))
    }

    // MARK: - FUSE temp files

    func testFuseTempPatternAndSweep() throws {
        XCTAssertTrue(FuseTempFiles.matchesPattern("fuse-" + UUID().uuidString))
        XCTAssertFalse(FuseTempFiles.matchesPattern("fuse-notes.txt"))
        XCTAssertFalse(FuseTempFiles.matchesPattern("cryptomako-enc-" + UUID().uuidString + ".c9r"))

        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("cm-fuse-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }

        let temp = FuseTempFiles.newURL(in: dir)
        XCTAssertTrue(FuseTempFiles.createEmpty(at: temp))
        let mode = try XCTUnwrap(FileManager.default.attributesOfItem(atPath: temp.path)[.posixPermissions] as? NSNumber)
        XCTAssertEqual(mode.intValue & 0o777, 0o600)

        let keep = dir.appendingPathComponent("fuse-keep.txt")
        try Data("x".utf8).write(to: keep)
        let subdir = dir.appendingPathComponent("fuse-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: subdir, withIntermediateDirectories: true)

        XCTAssertEqual(FuseTempFiles.sweep(in: dir), 1)
        XCTAssertFalse(FileManager.default.fileExists(atPath: temp.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: keep.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: subdir.path), "never removes directories")
    }

    // MARK: - S3 endpoint

    func testProductionS3RefusesPlainHTTP() {
        let settings = S3Settings(
            endpoint: URL(string: "http://minio.example:9000")!,
            region: "us-east-1",
            bucket: "b",
            accessKey: "a",
            secretKey: "s",
            pathStyle: true
        )
        XCTAssertThrowsError(try S3ObjectStore(settings: settings))
    }

    // MARK: - Helpers

    private func makeVault(passphrase: String = "test-passphrase-sec") async throws -> (URL, VaultSession) {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("cryptomako-sec-\(UUID().uuidString)", isDirectory: true)
        try VaultFixture.create(at: root, passphrase: passphrase)
        let session = try await VaultSession.unlock(
            location: .local(prefix: ""),
            passphrase: passphrase,
            store: DirectoryObjectStore(root: root)
        )
        return (root, session)
    }

    /// The root directory's ciphertext folder is the one whose dirid.c9r is empty.
    private func rootDirectoryFolder(in root: URL) -> URL? {
        let fm = FileManager.default
        guard let e = fm.enumerator(at: root.appendingPathComponent("d"), includingPropertiesForKeys: nil) else { return nil }
        for case let url as URL in e where url.lastPathComponent == "dirid.c9r" {
            if (try? Data(contentsOf: url))?.isEmpty == true {
                return url.deletingLastPathComponent()
            }
        }
        return nil
    }
}
