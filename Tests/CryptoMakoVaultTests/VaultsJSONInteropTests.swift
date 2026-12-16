import CryptoMakoShared
import Foundation
import XCTest

/// vaults.json written by every platform (fixtures/interop/vaults-json) must load on macOS.
final class VaultsJSONInteropTests: XCTestCase {
    private var tmp: URL!

    override func setUpWithError() throws {
        tmp = FileManager.default.temporaryDirectory.appendingPathComponent("cm-vaultsjson-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: tmp)
    }

    private func sample(_ name: String) throws -> Data {
        try Data(contentsOf: interopFixture("vaults-json", name))
    }

    private func write(_ data: Data) throws -> URL {
        let url = tmp.appendingPathComponent("vaults.json")
        try data.write(to: url)
        return url
    }

    private func load(_ data: Data) throws -> VaultProfilesStore? {
        VaultProfilesStore.load(from: try write(data))
    }

    /// Edits a sample as a JSON object (for missing/extra key cases).
    private func edited(_ name: String, _ change: (inout [String: Any]) -> Void) throws -> Data {
        var root = try XCTUnwrap(JSONSerialization.jsonObject(with: try sample(name)) as? [String: Any])
        var profiles = try XCTUnwrap(root["profiles"] as? [[String: Any]])
        change(&profiles[0])
        root["profiles"] = profiles
        return try JSONSerialization.data(withJSONObject: root)
    }

    func testMacSampleLoads() throws {
        let store = try XCTUnwrap(try load(try sample("macos.json")))
        XCTAssertEqual(store.profiles.count, 1)
        let p = store.profiles[0]
        XCTAssertEqual(p.name, "Home")
        // 1.2.12: a stored "CryptoMako - " prefix is dropped; Finder adds the app name itself.
        XCTAssertEqual(p.finderName, "Home")
        XCTAssertEqual(p.settings.storageMode, .s3)
        XCTAssertEqual(p.settings.bucket, "vault")
        XCTAssertTrue(p.settings.autoReconnect)
        XCTAssertTrue(p.removeFromMacWhenLocked)
        XCTAssertEqual(store.defaultVaultID, p.id)
    }

    func testLinuxSampleLoads() throws {
        let store = try XCTUnwrap(try load(try sample("linux.json")), "a vaults.json written by the Linux CLI must load")
        let p = try XCTUnwrap(store.profiles.first)
        XCTAssertNil(p.finderName)
        XCTAssertNil(p.domainIdentifier)
        XCTAssertEqual(p.settings.localVaultPath, "")
        XCTAssertTrue(p.removeFromMacWhenLocked)
        XCTAssertEqual(p.addedAt, ISO8601DateFormatter().date(from: "2026-12-15T22:03:03Z"))
        XCTAssertEqual(store.defaultVaultID, p.id)
    }

    /// Windows writes DateTimeOffset with fractional seconds and an offset, plus pathStyle.
    /// (Phase 1 flagged fractional seconds as M6; the macOS 26 Foundation decoder accepts them.)
    func testWindowsSampleLoads() throws {
        let store = try XCTUnwrap(try load(try sample("windows.json")), "a vaults.json written by Windows must load")
        let p = try XCTUnwrap(store.profiles.first)
        XCTAssertEqual(p.settings.bucket, "vault")
        XCTAssertTrue(p.removeFromMacWhenLocked)
        XCTAssertEqual(p.addedAt.timeIntervalSince1970, 1_797_369_547.123, accuracy: 0.001)
        XCTAssertEqual(store.defaultVaultID, p.id)
    }

    func testMissingOptionalKeysDefault() throws {
        let data = try edited("macos.json") { p in
            p.removeValue(forKey: "finderName")
            p.removeValue(forKey: "domainIdentifier")
            p.removeValue(forKey: "removeFromMacWhenLocked")
            var s = p["settings"] as! [String: Any]
            for k in ["storageMode", "region", "prefix", "localVaultPath", "autoReconnect"] { s.removeValue(forKey: k) }
            p["settings"] = s
        }
        let p = try XCTUnwrap(try load(data)?.profiles.first)
        XCTAssertFalse(p.removeFromMacWhenLocked)
        XCTAssertNil(p.finderName)
        XCTAssertFalse(p.settings.autoReconnect)
        XCTAssertEqual(p.settings.bucket, "vault")
    }

    func testUnknownKeysAreIgnoredOnLoad() throws {
        let data = try edited("macos.json") { p in
            p["someFutureKey"] = ["nested": true]
            var s = p["settings"] as! [String: Any]
            s["pathStyle"] = true
            p["settings"] = s
        }
        XCTAssertNotNil(try load(data))
    }

    func testSaveThenLoadRoundTrips() throws {
        let store = try XCTUnwrap(try load(try sample("macos.json")))
        let url = tmp.appendingPathComponent("roundtrip.json")
        try store.save(to: url)
        XCTAssertEqual(VaultProfilesStore.load(from: url), store)
        // Written in the documented shape: ISO 8601 without fractional seconds, sorted keys.
        let text = try String(contentsOf: url, encoding: .utf8)
        XCTAssertTrue(text.contains("\"addedAt\" : \"2026-12-15T21:10:00Z\""), text)
    }

    func testGarbageReturnsNil() throws {
        XCTAssertNil(try load(Data("{not json".utf8)))
        XCTAssertNil(VaultProfilesStore.load(from: tmp.appendingPathComponent("missing.json")))
    }

    // MARK: Regressions (review M6)

    func testRegressionMissingUsesLegacyStorageAndAddedAt() throws {
        let store = try XCTUnwrap(try load(try sample("minimal.json")))
        let p = try XCTUnwrap(store.profiles.first)
        XCTAssertFalse(p.usesLegacyStorage)
        XCTAssertEqual(p.settings.region, "us-east-1")
        XCTAssertEqual(p.settings.storageMode, .s3)
    }

    func testRegressionUnknownKeysKeptOnSave() throws {
        let data = try edited("macos.json") { p in
            var s = p["settings"] as! [String: Any]
            s["pathStyle"] = true
            p["settings"] = s
        }
        let store = try XCTUnwrap(try load(data))
        let url = tmp.appendingPathComponent("resaved.json")
        try store.save(to: url)
        XCTAssertTrue(try String(contentsOf: url, encoding: .utf8).contains("pathStyle"))
    }

    func testUnknownKeysAtEveryLevelSurviveRoundTrip() throws {
        let data = try edited("macos.json") { p in
            p["windowsOnly"] = ["a": [1, 2.5, "x", nil, true]] as [String: Any]
        }
        var obj = try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
        obj["futureTopLevel"] = 7
        let store = try XCTUnwrap(try load(try JSONSerialization.data(withJSONObject: obj)))
        let url = tmp.appendingPathComponent("levels.json")
        try store.save(to: url)
        let back = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any])
        XCTAssertEqual(back["futureTopLevel"] as? Int, 7)
        let p = try XCTUnwrap((back["profiles"] as? [[String: Any]])?.first)
        let w = try XCTUnwrap(p["windowsOnly"] as? [String: Any])
        XCTAssertEqual((w["a"] as? [Any])?.count, 5)
        XCTAssertEqual(VaultProfilesStore.load(from: url), store)
    }
}
