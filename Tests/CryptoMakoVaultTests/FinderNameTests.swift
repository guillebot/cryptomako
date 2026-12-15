import CryptoMakoShared
import Foundation
import XCTest

/// 1.2.6: optional per-vault "Name in Finder" (vaults.json "finderName") and the
/// connection form labels.
final class FinderNameTests: XCTestCase {
    private var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory
            .appendingPathComponent("cm-findername-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
    }

    func testDefaultFinderName() {
        XCTAssertEqual(VaultFinderName.defaultFinderName(forVaultName: "Vault"), "CryptoMako - Vault")
        XCTAssertEqual(VaultFinderName.defaultFinderName(forVaultName: "truenas-vault"), "CryptoMako - truenas-vault")
        XCTAssertEqual(VaultFinderName.defaultFinderName(forVaultName: "  Fotos  "), "CryptoMako - Fotos")
        // The vault migrated from the single-vault app is called "CryptoMako".
        XCTAssertEqual(VaultFinderName.defaultFinderName(forVaultName: "CryptoMako"), "CryptoMako - Vault")
        XCTAssertEqual(VaultFinderName.defaultFinderName(forVaultName: "cryptomako"), "CryptoMako - Vault")
        XCTAssertEqual(VaultFinderName.defaultFinderName(forVaultName: ""), "CryptoMako - Vault")
        XCTAssertEqual(VaultFinderName.cloudStorageFolderName("CryptoMako - Vault"), "CryptoMako-CryptoMako-Vault")
    }

    func testEveryDefaultIsAValidFinderName() {
        let longest = String(repeating: "a", count: VaultFinderName.maxLength)
        for name in ["Vault", "Fotos familia (2024)", "trabajo_v2.1-final", "Café", longest, "CryptoMako"] {
            let shown = VaultFinderName.defaultFinderName(forVaultName: name)
            XCTAssertNil(VaultFinderName.finderNameProblem(shown, others: []), shown)
        }
    }

    func testFinderNameRules() {
        XCTAssertNil(VaultFinderName.finderNameProblem("", others: []), "empty = default")
        XCTAssertNil(VaultFinderName.finderNameProblem("   ", others: []), "blank = default")
        XCTAssertEqual(VaultFinderName.finderNameProblem("..", others: []), .empty)
        XCTAssertEqual(VaultFinderName.finderNameProblem(".x", others: []), .leadingDot)
        XCTAssertEqual(VaultFinderName.finderNameProblem("a/b", others: []), .disallowedCharacter("/"))
        let limit = VaultFinderName.finderNameMaxLength
        XCTAssertNil(VaultFinderName.finderNameProblem(String(repeating: "a", count: limit), others: []))
        XCTAssertEqual(VaultFinderName.finderNameProblem(String(repeating: "a", count: limit + 1), others: []), .tooLongFinderName(limit))
        XCTAssertEqual(
            VaultFinderName.finderNameProblem("cryptomako - work", others: ["CryptoMako - Work"]),
            .duplicate("CryptoMako - Work")
        )
        // Same CloudStorage folder once spaces are removed.
        XCTAssertEqual(VaultFinderName.finderNameProblem("CryptoMako-Work", others: ["CryptoMako - Work"]), .duplicate("CryptoMako - Work"))
        XCTAssertEqual(VaultFinderName.storedFinderName("  "), nil)
        XCTAssertEqual(VaultFinderName.storedFinderName(" Fotos "), "Fotos")
    }

    func testProfileWithoutFinderNameUsesDefault() throws {
        let json = #"{"defaultVaultID":"A","profiles":[{"addedAt":"2026-12-11T10:00:00Z","domainIdentifier":"cryptomako.x","id":"A","name":"CryptoMako","settings":{"accessKey":"AK","autoReconnect":true,"bucket":"b","endpoint":"https://e","prefix":"","region":"us-east-1","storageMode":"s3"},"usesLegacyStorage":true},{"addedAt":"2026-12-11T10:00:00Z","id":"B","name":"truenas-vault","settings":{"accessKey":"AK","autoReconnect":false,"bucket":"w","endpoint":"https://e","prefix":"p/","region":"us-east-1","storageMode":"s3"},"usesLegacyStorage":false}],"version":1}"#
        let url = dir.appendingPathComponent("vaults.json")
        try Data(json.utf8).write(to: url)
        let store = try XCTUnwrap(VaultProfilesStore.load(from: url))
        XCTAssertEqual(store.profiles.map(\.finderName), [nil, nil])
        XCTAssertEqual(store.profiles.map(\.effectiveFinderName), ["CryptoMako - Vault", "CryptoMako - truenas-vault"])
        // Saving without a custom name writes no finderName key (other platforms see no change).
        try store.save(to: url)
        let saved = try String(contentsOf: url, encoding: .utf8)
        XCTAssertFalse(saved.contains("finderName"), saved)
    }

    func testFinderNameRoundTrip() throws {
        let url = dir.appendingPathComponent("vaults.json")
        var p = VaultProfile(name: "Vault", settings: VaultSettings(), finderName: "  Fotos de casa ")
        XCTAssertEqual(p.finderName, "Fotos de casa")
        XCTAssertEqual(p.effectiveFinderName, "Fotos de casa")
        let store = VaultProfilesStore(profiles: [p])
        try store.save(to: url)
        let back = try XCTUnwrap(VaultProfilesStore.load(from: url))
        XCTAssertEqual(back.profiles.first?.finderName, "Fotos de casa")
        XCTAssertTrue(try String(contentsOf: url, encoding: .utf8).contains("\"finderName\""))
        p = VaultProfile(name: "Vault", settings: VaultSettings(), finderName: "")
        XCTAssertNil(p.finderName)
        XCTAssertEqual(p.effectiveFinderName, "CryptoMako - Vault")
    }

    func testConnectionLabels() {
        XCTAssertEqual(VaultFieldLabels.accessKeyID, "Access key ID")
        XCTAssertEqual(VaultFieldLabels.secretAccessKey, "Secret access key")
        XCTAssertEqual(VaultFieldLabels.bucket, "Bucket")
        XCTAssertEqual(VaultFieldLabels.prefix, "Prefix (optional folder inside the bucket)")
        XCTAssertEqual(VaultFieldLabels.endpoint, "Endpoint URL")
        XCTAssertEqual(VaultFieldLabels.region, "Region")
        XCTAssertEqual(VaultFieldLabels.finderName, "Name in Finder (optional)")
        XCTAssertEqual(VaultFieldLabels.finderNameHelp(vaultName: "Vault"), "Shown in Finder → Locations. Leave empty for “CryptoMako - Vault”.")
        XCTAssertEqual(VaultFieldLabels.missingAccessKeyID, "Enter the access key ID.")
        XCTAssertEqual(VaultFieldLabels.missingSecretAccessKey, "Enter the secret access key.")
    }
}
