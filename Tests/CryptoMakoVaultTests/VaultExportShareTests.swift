import CryptoMakoShared
import Foundation
import XCTest

/// 1.2.11: encrypted .cryptomako-vault export/import and the cross-platform share string.
final class VaultExportShareTests: XCTestCase {
    static let fixtures = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent("fixtures/vault-share/v1.json")

    func settings() -> VaultSettings {
        VaultSettings(endpoint: "https://s3.example.invalid:9000", region: "us-east-1", bucket: "test-bucket",
                      prefix: "photos/", accessKey: "TESTACCESSKEY0000000")
    }

    // Use fewer iterations in tests for speed where the default isn't under test.
    let fastIterations = 100_000

    func testExportImportRoundTrip() throws {
        let profile = VaultProfile(name: "Test Vault", settings: settings(), finderName: "Fotos")
        let payload = VaultExportPayload(profile: profile, s3SecretKey: "TEST-SECRET-NOT-REAL", vaultPassword: "dummy-vault-password")
        let file = try VaultExportFile.seal(payload, passphrase: "export-pass-123", iterations: fastIterations)
        let text = String(decoding: file, as: UTF8.self)
        XCTAssertFalse(text.contains("dummy-vault-password"), "secrets must not be in the file in plaintext")
        XCTAssertFalse(text.contains("TEST-SECRET-NOT-REAL"))
        XCTAssertTrue(text.contains("pbkdf2-hmac-sha256"))
        let back = try VaultExportFile.open(file, passphrase: "export-pass-123")
        XCTAssertEqual(back, payload)
        XCTAssertEqual(back.finderName, "Fotos")
        XCTAssertEqual(back.settings.bucket, "test-bucket")
    }

    func testDefaultIterationsAreStrong() {
        XCTAssertGreaterThanOrEqual(VaultExportFile.defaultIterations, 600_000)
    }

    func testWrongPassphraseFails() throws {
        let payload = VaultExportPayload(profile: VaultProfile(name: "V", settings: settings()), s3SecretKey: "s", vaultPassword: "p")
        let file = try VaultExportFile.seal(payload, passphrase: "correct-horse", iterations: fastIterations)
        XCTAssertThrowsError(try VaultExportFile.open(file, passphrase: "wrong-horse")) {
            XCTAssertEqual($0 as? VaultExportFile.ExportError, .wrongPassphraseOrDamaged)
        }
    }

    func testCorruptAndTamperedFilesFail() throws {
        XCTAssertThrowsError(try VaultExportFile.open(Data("not json".utf8), passphrase: "x"))
        XCTAssertThrowsError(try VaultExportFile.open(Data(#"{"hello":"world"}"#.utf8), passphrase: "x"))
        let payload = VaultExportPayload(profile: VaultProfile(name: "V", settings: settings()), s3SecretKey: "s", vaultPassword: "p")
        let file = try VaultExportFile.seal(payload, passphrase: "correct-horse", iterations: fastIterations)
        var obj = try XCTUnwrap(JSONSerialization.jsonObject(with: file) as? [String: Any])
        var sealed = try XCTUnwrap(Data(base64Encoded: obj["sealed"] as! String))
        sealed[sealed.count - 1] ^= 0xff
        obj["sealed"] = sealed.base64EncodedString()
        let tampered = try JSONSerialization.data(withJSONObject: obj)
        XCTAssertThrowsError(try VaultExportFile.open(tampered, passphrase: "correct-horse"))
        // Header is authenticated: lowering the iteration count fails too.
        obj = try XCTUnwrap(JSONSerialization.jsonObject(with: file) as? [String: Any])
        var kdf = obj["kdf"] as! [String: Any]
        kdf["iterations"] = 100_001
        obj["kdf"] = kdf
        XCTAssertThrowsError(try VaultExportFile.open(try JSONSerialization.data(withJSONObject: obj), passphrase: "correct-horse"))
    }

    func testPassphraseChecks() {
        XCTAssertThrowsError(try VaultExportFile.checkPassphrase("short", confirmation: "short"))
        XCTAssertThrowsError(try VaultExportFile.checkPassphrase("long-enough-1", confirmation: "long-enough-2"))
        XCTAssertNoThrow(try VaultExportFile.checkPassphrase("long-enough-1", confirmation: "long-enough-1"))
    }

    /// A legacy profile keeps its secrets under the legacy accounts; export reads
    /// exactly those names.
    func testLegacySourceExportUsesLegacyKeychainNames() throws {
        let legacy = VaultProfile(name: "CryptoMako", settings: settings(), usesLegacyStorage: true)
        let files = legacy.stateFiles(directory: nil)
        XCTAssertEqual(files.passwordAccount, "vault-password")
        XCTAssertEqual(files.secretKeyAccount, "s3-secret-key")

        // Simulated keychain keyed by account.
        let keychain = ["vault-password": "dummy-vault-password", "s3-secret-key": "TEST-SECRET-NOT-REAL"]
        let payload = VaultExportPayload(
            profile: legacy,
            s3SecretKey: keychain[files.secretKeyAccount] ?? "",
            vaultPassword: keychain[files.passwordAccount] ?? ""
        )
        let file = try VaultExportFile.seal(payload, passphrase: "export-pass-123", iterations: fastIterations)
        let back = try VaultExportFile.open(file, passphrase: "export-pass-123")
        XCTAssertEqual(back.vaultPassword, "dummy-vault-password")
        XCTAssertEqual(back.s3SecretKey, "TEST-SECRET-NOT-REAL")
        XCTAssertEqual(back.name, "CryptoMako")
    }

    /// Importing into a store that already has a legacy vault (e.g. the Studio's
    /// TrueNAS vault) must never reuse the legacy Keychain names.
    func testImportIntoStoreWithLegacyProfileIsNonLegacy() throws {
        let legacy = VaultProfile(id: "legacy", name: "truenas-vault", settings: settings(), usesLegacyStorage: true)
        let payload = VaultExportPayload(
            profile: VaultProfile(name: "truenas-vault", settings: settings(), usesLegacyStorage: true),
            s3SecretKey: "TEST-SECRET-NOT-REAL", vaultPassword: "dummy-vault-password"
        )
        let plan = VaultImportPlanner.plan(payload, existing: [legacy], newID: "NEW-ID")
        XCTAssertFalse(plan.profile.usesLegacyStorage)
        XCTAssertEqual(plan.profile.id, "NEW-ID")
        XCTAssertNil(plan.profile.domainIdentifier)
        XCTAssertEqual(plan.profile.name, "truenas-vault 2")
        let files = plan.profile.stateFiles(directory: nil)
        XCTAssertEqual(files.passwordAccount, "vault-password.NEW-ID")
        XCTAssertEqual(files.secretKeyAccount, "s3-secret-key.NEW-ID")
        XCTAssertNotEqual(files.passwordAccount, legacy.stateFiles(directory: nil).passwordAccount)
        // Finder name clash: the legacy vault shows "CryptoMako - truenas-vault".
        XCTAssertNotEqual(
            VaultFinderName.folderKey(plan.profile.effectiveFinderName),
            VaultFinderName.folderKey(legacy.effectiveFinderName)
        )
        XCTAssertEqual(plan.vaultPassword, "dummy-vault-password")

        // Persist and reload: still non-legacy.
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("cm-import-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let url = dir.appendingPathComponent("vaults.json")
        try VaultProfilesStore(profiles: [legacy, plan.profile]).save(to: url)
        let back = try XCTUnwrap(VaultProfilesStore.load(from: url))
        XCTAssertEqual(back.profiles.map(\.usesLegacyStorage), [true, false])
    }

    func testImportIntoEmptyStoreIsStillNonLegacy() {
        let payload = VaultExportPayload(profile: VaultProfile(name: "A", settings: settings()), s3SecretKey: "", vaultPassword: "p")
        let plan = VaultImportPlanner.plan(payload, existing: [])
        XCTAssertFalse(plan.profile.usesLegacyStorage)
    }

    // MARK: Share string

    struct Vectors: Decodable {
        struct Vector: Decodable {
            struct Fields: Decodable {
                var name, endpoint, region, bucket, prefix, accessKeyId, secretAccessKey, vaultPassword: String
                var pathStyle: Bool
            }
            var name: String
            var payload: String
            var json: String
            var fields: Fields
        }
        var vectors: [Vector]
    }

    func testCanonicalVectors() throws {
        let vectors = try JSONDecoder().decode(Vectors.self, from: Data(contentsOf: Self.fixtures)).vectors
        XCTAssertEqual(vectors.count, 3)
        for v in vectors {
            XCTAssertTrue(v.payload.hasPrefix("cryptomako-vault:1:"), v.name)
            let body = String(v.payload.dropFirst("cryptomako-vault:1:".count))
            XCTAssertFalse(body.contains("="), "no padding: \(v.name)")
            XCTAssertFalse(body.contains("+") || body.contains("/"), "base64url: \(v.name)")
            XCTAssertEqual(VaultSharePayload.base64urlDecode(body).map { String(decoding: $0, as: UTF8.self) }, v.json, v.name)
            let p = try VaultSharePayload.decode(v.payload)
            XCTAssertEqual(p.name, v.fields.name, v.name)
            XCTAssertEqual(p.endpoint, v.fields.endpoint, v.name)
            XCTAssertEqual(p.region, v.fields.region, v.name)
            XCTAssertEqual(p.bucket, v.fields.bucket, v.name)
            XCTAssertEqual(p.prefix, v.fields.prefix, v.name)
            XCTAssertEqual(p.pathStyle, v.fields.pathStyle, v.name)
            XCTAssertEqual(p.accessKeyId, v.fields.accessKeyId, v.name)
            XCTAssertEqual(p.secretAccessKey, v.fields.secretAccessKey, v.name)
            XCTAssertEqual(p.vaultPassword, v.fields.vaultPassword, v.name)
        }
    }

    func testShareRoundTripAndUnpaddedOutput() throws {
        for name in ["A", "AB", "ABC", "Vault ñ/?"] {
            let p = VaultSharePayload(name: name, endpoint: "https://s3.example.invalid", bucket: "b",
                                      accessKeyId: "TESTACCESSKEY0000000", secretAccessKey: "s>~?", vaultPassword: "pw ü")
            let s = try p.encoded()
            XCTAssertTrue(s.hasPrefix("cryptomako-vault:1:"))
            XCTAssertFalse(s.contains("="))
            XCTAssertEqual(try VaultSharePayload.decode(s), p, name)
            XCTAssertEqual(try VaultSharePayload.decode("\n  \(s)\n"), p)
        }
    }

    func testShareRejectsBadInput() {
        XCTAssertThrowsError(try VaultSharePayload.decode("hello"))
        XCTAssertThrowsError(try VaultSharePayload.decode("cryptomako-vault:2:eyJ2IjoyfQ"))
        XCTAssertThrowsError(try VaultSharePayload.decode("cryptomako-vault:1:!!!"))
        XCTAssertThrowsError(try VaultSharePayload.decode("cryptomako-vault:1:" + VaultSharePayload.base64urlEncode(Data("[]".utf8))))
        XCTAssertThrowsError(try VaultSharePayload.decode("cryptomako-vault:1:" + VaultSharePayload.base64urlEncode(Data(#"{"v":1,"name":"x"}"#.utf8))))
    }

    func testShareImportPlanKeepsPathStyleFalse() throws {
        let share = try VaultSharePayload.decode(
            "cryptomako-vault:1:" + VaultSharePayload.base64urlEncode(Data(#"{"v":1,"name":"P","endpoint":"https://s3.example.invalid","bucket":"b","pathStyle":false}"#.utf8))
        )
        let plan = VaultImportPlanner.plan(share.exportPayload(), existing: [])
        XCTAssertEqual(plan.profile.settings.unknownKeys["pathStyle"], .bool(false))
        XCTAssertFalse(plan.profile.usesLegacyStorage)
        let again = VaultSharePayload(profile: plan.profile, secretAccessKey: "", vaultPassword: "")
        XCTAssertFalse(again.pathStyle)
    }
}
