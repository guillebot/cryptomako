@testable import CryptoMakoShared
import XCTest

final class CLIVaultsTests: XCTestCase {
    private var dir: URL!
    private var storeURL: URL { dir.appendingPathComponent("vaults.json") }
    private var pocURL: URL { dir.appendingPathComponent("poc.json") }

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("cliv-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDown() {
        try? FileManager.default.removeItem(at: dir)
    }

    private func writePoc(bucket: String = "photos") throws {
        let json = #"{"endpoint":"https://s3.example.com","region":"us-east-1","bucket":"\#(bucket)","prefix":"vault/","accessKey":"AK"}"#
        try Data(json.utf8).write(to: pocURL)
    }

    func testMigratesPocJsonIntoVaultOneIdempotently() throws {
        try writePoc()
        let first = try CLIVaults.loadOrMigrate(storeURL: storeURL, pocURL: pocURL, newID: { "v1" })
        XCTAssertEqual(first.profiles.count, 1)
        XCTAssertEqual(first.profiles[0].name, "CryptoMako")
        XCTAssertTrue(first.profiles[0].usesLegacyStorage)
        XCTAssertEqual(first.profiles[0].settings.bucket, "photos")
        // Second run: nothing rewritten, same id.
        let again = try CLIVaults.loadOrMigrate(storeURL: storeURL, pocURL: pocURL, newID: { "other" })
        XCTAssertEqual(again, first)
        // poc.json is never touched; vault #1 follows it live.
        try writePoc(bucket: "photos2")
        XCTAssertEqual(CLIVaults.settings(for: again.profiles[0], pocURL: pocURL).bucket, "photos2")
    }

    func testFreshInstallHasNoVaults() throws {
        let store = try CLIVaults.loadOrMigrate(storeURL: storeURL, pocURL: pocURL)
        XCTAssertTrue(store.profiles.isEmpty)
        XCTAssertNil(CLIVaults.defaultProfile(in: store))
    }

    func testAddRemoveRenameUseWithNamingRules() throws {
        var store = VaultProfilesStore()
        var s = VaultSettings(endpoint: "https://s3.example.com", bucket: "work-bucket", accessKey: "AK")
        let a = try CLIVaults.add(name: nil, settings: s, to: &store, newID: "a")
        XCTAssertEqual(a.name, "work-bucket", "defaults to the bucket")
        s.bucket = "Work Bucket"
        let b = try CLIVaults.add(name: nil, settings: s, to: &store, newID: "b")
        XCTAssertNotEqual(VaultFinderName.folderKey(b.name), VaultFinderName.folderKey(a.name))
        XCTAssertThrowsError(try CLIVaults.add(name: "WORK-BUCKET", settings: s, to: &store))
        XCTAssertThrowsError(try CLIVaults.add(name: ".hidden", settings: s, to: &store))
        XCTAssertThrowsError(try CLIVaults.add(name: "a/b", settings: s, to: &store))
        XCTAssertThrowsError(try CLIVaults.add(name: String(repeating: "x", count: 41), settings: s, to: &store))

        XCTAssertEqual(try CLIVaults.find("work bucket", in: store).id, "b")
        XCTAssertEqual(try CLIVaults.find("a", in: store).id, "a")
        XCTAssertThrowsError(try CLIVaults.find("nope", in: store))

        try CLIVaults.use("b", in: &store)
        XCTAssertEqual(CLIVaults.defaultProfile(in: store)?.id, "b")
        try CLIVaults.rename("b", to: "Photos (2026)", in: &store)
        XCTAssertEqual(try CLIVaults.find("photos(2026)", in: store).id, "b")
        XCTAssertThrowsError(try CLIVaults.rename("b", to: "work-bucket", in: &store))
        try CLIVaults.remove("b", from: &store)
        XCTAssertNil(store.defaultVaultID)
        XCTAssertEqual(store.profiles.map(\.id), ["a"])
    }

    func testPerVaultEnvVars() {
        let p = VaultProfile(id: "x", name: "Work Photos-1", settings: VaultSettings())
        XCTAssertEqual(CLIVaults.envName("CRYPTOMAKO_PASSWORD", for: p), "CRYPTOMAKO_PASSWORD_WORK_PHOTOS_1")
        XCTAssertEqual(CLIVaults.envVar("CRYPTOMAKO_PASSWORD", for: p, environment: [:]), "CRYPTOMAKO_PASSWORD")
        XCTAssertEqual(
            CLIVaults.envVar("CRYPTOMAKO_PASSWORD", for: p, environment: ["CRYPTOMAKO_PASSWORD_WORK_PHOTOS_1": "x"]),
            "CRYPTOMAKO_PASSWORD_WORK_PHOTOS_1"
        )
    }

    func testDefaultVaultIDRoundTripsAndOldFilesDecode() throws {
        let old = #"{"version":1,"profiles":[]}"#
        let s = try JSONDecoder.vaultProfiles.decode(VaultProfilesStore.self, from: Data(old.utf8))
        XCTAssertNil(s.defaultVaultID)
        var store = VaultProfilesStore(defaultVaultID: "z")
        store.profiles = []
        try store.save(to: storeURL)
        XCTAssertEqual(VaultProfilesStore.load(from: storeURL)?.defaultVaultID, "z")
    }
}
