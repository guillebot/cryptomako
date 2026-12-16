import CryptoMakoShared
import Foundation
import XCTest

/// Per-vault "Hide from Spotlight": vaults.json key hideFromSpotlight (off by default)
/// and the ".noindex" domain displayName that keeps the CloudStorage folder unindexed.
final class SpotlightHidingTests: XCTestCase {
    var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("cm-spotlight-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
    }

    func testDomainDisplayName() {
        XCTAssertEqual(SpotlightHiding.domainDisplayName(finderName: "CryptoMako - Vault", hidden: false), "CryptoMako - Vault")
        XCTAssertEqual(SpotlightHiding.domainDisplayName(finderName: "CryptoMako - Vault", hidden: true), "CryptoMako - Vault.noindex")
        // Already ending in .noindex: never doubled, whatever the case.
        XCTAssertEqual(SpotlightHiding.domainDisplayName(finderName: "Archive.noindex", hidden: true), "Archive.noindex")
        XCTAssertEqual(SpotlightHiding.domainDisplayName(finderName: "Archive.NoIndex", hidden: true), "Archive.NoIndex")
        XCTAssertTrue(SpotlightHiding.isNoIndexName("x.noindex"))
        XCTAssertFalse(SpotlightHiding.isNoIndexName("x.noindex.txt"))
    }

    func testCloudStorageFolderGetsNoIndexSuffix() {
        let hidden = SpotlightHiding.domainDisplayName(finderName: "CryptoMako - truenas vault", hidden: true)
        XCTAssertEqual(VaultFinderName.cloudStorageFolderName(hidden), "CryptoMako-CryptoMako-truenasvault.noindex")
    }

    func testProfileDefaultsOffAndRoundTrips() throws {
        let url = dir.appendingPathComponent("vaults.json")
        var p = VaultProfile(name: "Vault", settings: VaultSettings())
        XCTAssertFalse(p.hideFromSpotlight)
        XCTAssertEqual(p.domainDisplayName, "CryptoMako - Vault")
        try VaultProfilesStore(profiles: [p]).save(to: url)
        XCTAssertFalse(try String(contentsOf: url, encoding: .utf8).contains("hideFromSpotlight"))

        p.hideFromSpotlight = true
        p.finderName = "Fotos"
        XCTAssertEqual(p.domainDisplayName, "Fotos.noindex")
        try VaultProfilesStore(profiles: [p]).save(to: url)
        let back = try XCTUnwrap(VaultProfilesStore.load(from: url))
        XCTAssertEqual(back.profiles.first?.hideFromSpotlight, true)
        XCTAssertEqual(back.profiles.first?.domainDisplayName, "Fotos.noindex")
    }

    func testOlderVaultsJSONWithoutKeyStaysOff() throws {
        let url = dir.appendingPathComponent("vaults.json")
        let json = """
        {"version":1,"profiles":[{"id":"a","name":"Vault","settings":{},"usesLegacyStorage":true,
          "addedAt":"2026-12-11T17:25:23Z","removeFromMacWhenLocked":true}]}
        """
        try Data(json.utf8).write(to: url)
        let store = try XCTUnwrap(VaultProfilesStore.load(from: url))
        XCTAssertEqual(store.profiles.first?.hideFromSpotlight, false)
        XCTAssertEqual(store.profiles.first?.removeFromMacWhenLocked, true)
    }

    func testKeyFromOtherPlatformIsNotTreatedAsUnknown() throws {
        let url = dir.appendingPathComponent("vaults.json")
        let json = """
        {"version":1,"profiles":[{"id":"a","name":"Vault","settings":{},"hideFromSpotlight":true}]}
        """
        try Data(json.utf8).write(to: url)
        let store = try XCTUnwrap(VaultProfilesStore.load(from: url))
        let p = try XCTUnwrap(store.profiles.first)
        XCTAssertTrue(p.hideFromSpotlight)
        XCTAssertNil(p.unknownKeys["hideFromSpotlight"])
    }
}
