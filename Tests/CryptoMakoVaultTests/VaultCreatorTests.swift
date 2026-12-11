import CryptoMakoS3
@testable import CryptoMakoVault
import CryptomatorCryptoLib
import XCTest

final class VaultCreatorTests: XCTestCase {
    private func location(_ prefix: String = "") -> VaultLocation {
        VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: prefix, accessKey: "k")
    }

    func testProbeEmptyBucket() async throws {
        let store = InMemoryStore(objects: [:])
        let probe = try await VaultCreator.probe(store: store, location: location())
        XCTAssertEqual(probe, .empty)
    }

    func testCreateThenUnlockWithExistingReaderAndWrite() async throws {
        for prefix in ["", "family/"] {
            let store = InMemoryStore(objects: ["unrelated.txt": Data("keep".utf8)])
            let loc = location(prefix)
            let created = try await VaultCreator.create(store: store, location: loc, passphrase: "correct horse battery")
            XCTAssertEqual(created.config.format, 8)
            XCTAssertEqual(created.config.cipherCombo, "SIV_GCM")
            XCTAssertNotNil(created.config.jti)

            // Independent unlock through the normal reader.
            let session = try await VaultSession.unlock(location: loc, passphrase: "correct horse battery", store: store)
            XCTAssertEqual(session.config.jti, created.config.jti)
            let rootListing = try await session.list(dirId: "")
            XCTAssertEqual(rootListing.count, 0)

            // Masterkey file is stock Cryptomator format with policy-safe scrypt.
            let mk = try XCTUnwrap(store.objects[loc.key("masterkey.cryptomator")])
            let json = try XCTUnwrap(JSONSerialization.jsonObject(with: mk) as? [String: Any])
            XCTAssertEqual(json["scryptCostParam"] as? Int, 32768)
            XCTAssertEqual(json["scryptBlockSize"] as? Int, 8)
            XCTAssertEqual(json["version"] as? Int, 999)
            XCTAssertNoThrow(try ScryptPolicy.check(masterkeyFileData: mk))
            XCTAssertNoThrow(try MasterkeyFile.withContentFromData(data: mk).unlock(passphrase: "correct horse battery"))

            // Root directory exists at the expected d/ path with an encrypted dirid backup.
            let rootKey = session.rootCipherPrefix + "dirid.c9r"
            XCTAssertTrue(rootKey.hasPrefix(prefix + "d/"))
            let dirid = try XCTUnwrap(store.objects[rootKey])
            XCTAssertEqual(dirid.count, 68, "header-only encrypted empty file")
            XCTAssertEqual(Set(store.objects.keys), [
                "unrelated.txt", loc.key("masterkey.cryptomator"), loc.key("vault.cryptomator"), rootKey,
            ])
            XCTAssertEqual(store.objects["unrelated.txt"], Data("keep".utf8))

            // It is a working vault: write a file and read it back.
            let clear = FileManager.default.temporaryDirectory.appendingPathComponent("vc-\(UUID().uuidString)")
            try Data("hello new vault\n".utf8).write(to: clear)
            defer { try? FileManager.default.removeItem(at: clear) }
            _ = try await session.createOrOverwriteFile(parentDirId: "", cleartextName: "hello.txt", contentsURL: clear)
            let back = try await session.cat(cleartextPath: "/hello.txt")
            XCTAssertEqual(String(data: back, encoding: .utf8), "hello new vault\n")

            let probe = try await VaultCreator.probe(store: store, location: loc)
            XCTAssertEqual(probe, .existingVault)
        }
    }

    func testWrongPasswordDoesNotUnlockCreatedVault() async throws {
        let store = InMemoryStore(objects: [:])
        _ = try await VaultCreator.create(store: store, location: location(), passphrase: "right password")
        do {
            _ = try await VaultSession.unlock(location: location(), passphrase: "wrong password", store: store)
            XCTFail("unlocked with the wrong password")
        } catch {}
    }

    func testRefusesWhenAnyVaultFileExistsAndNeverOverwrites() async throws {
        let cases: [String: Data] = [
            "vault.cryptomator": Data("existing".utf8),
            "masterkey.cryptomator": Data("existing".utf8),
            "d/AB/CDEF/dirid.c9r": Data("existing".utf8),
        ]
        for (key, data) in cases {
            let store = InMemoryStore(objects: [key: data])
            do {
                _ = try await VaultCreator.create(store: store, location: location(), passphrase: "password123")
                XCTFail("created over \(key)")
            } catch let VaultCreator.CreateError.notEmpty(found) {
                XCTAssertFalse(found.isEmpty)
            }
            XCTAssertEqual(store.objects, [key: data], "store must be untouched")
        }
        let partial = InMemoryStore(objects: ["masterkey.cryptomator": Data()])
        let probe = try await VaultCreator.probe(store: partial, location: location())
        XCTAssertEqual(probe, .partialVault(["masterkey.cryptomator"]))
    }

    func testDifferentPrefixIsIndependent() async throws {
        let store = InMemoryStore(objects: [:])
        _ = try await VaultCreator.create(store: store, location: location("a/"), passphrase: "password123")
        let probeB = try await VaultCreator.probe(store: store, location: location("b/"))
        XCTAssertEqual(probeB, .empty)
    }

    func testPasswordRules() {
        XCTAssertNotNil(VaultCreator.passwordProblem("short", confirm: "short"))
        XCTAssertNotNil(VaultCreator.passwordProblem("longenough1", confirm: "different1"))
        XCTAssertNil(VaultCreator.passwordProblem("longenough1", confirm: "longenough1"))
    }

    /// Local directory layout identical to S3 keys: lets the Go and Windows
    /// readers open a Swift-created vault (cross-implementation check).
    func testCreateOnDirectoryStoreForCrossCheck() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vc-dir-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: root) }
        let store = DirectoryObjectStore(root: root)
        let s = try await VaultCreator.create(store: store, location: .local(), passphrase: "password123")
        XCTAssertEqual(s.config.format, 8)
        XCTAssertTrue(FileManager.default.fileExists(atPath: root.appendingPathComponent("vault.cryptomator").path))
    }
}
