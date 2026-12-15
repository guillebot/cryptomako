import CryptoMakoShared
import XCTest

final class ReleaseVersionTests: XCTestCase {
    func testNormalizeTag() {
        XCTAssertEqual(ReleaseVersion.normalizeTag("v1.2.6"), "1.2.6")
        XCTAssertEqual(ReleaseVersion.normalizeTag("V1.2.6"), "1.2.6")
        XCTAssertEqual(ReleaseVersion.normalizeTag("  1.2.6\n"), "1.2.6")
        XCTAssertEqual(ReleaseVersion.normalizeTag("1.2.6-dev"), "1.2.6")
        XCTAssertEqual(ReleaseVersion.normalizeTag("v1.3.0-dev+abc"), "1.3.0")
        XCTAssertEqual(ReleaseVersion.normalizeTag(""), "")
    }

    func testCompareNumericSegments() {
        XCTAssertEqual(ReleaseVersion.compare("1.10.0", "1.2.3"), .orderedDescending)
        XCTAssertEqual(ReleaseVersion.compare("1.2.3", "1.10.0"), .orderedAscending)
        XCTAssertEqual(ReleaseVersion.compare("1.2.6", "1.2.6"), .orderedSame)
        XCTAssertEqual(ReleaseVersion.compare("1.2", "1.2.0"), .orderedSame)
        XCTAssertEqual(ReleaseVersion.compare("1.2.0.1", "1.2"), .orderedDescending)
        XCTAssertEqual(ReleaseVersion.compare("2", "1.99.99"), .orderedDescending)
    }

    func testCompareNonNumericSegments() {
        XCTAssertEqual(ReleaseVersion.compare("1.2.rc2", "1.2.rc10"), .orderedAscending)
        XCTAssertEqual(ReleaseVersion.compare("1.2.b", "1.2.a"), .orderedDescending)
    }

    func testEvaluateNewerRelease() {
        let json: [String: Any] = ["tag_name": "v1.2.7", "html_url": "https://github.com/guillebot/cryptomako/releases/tag/v1.2.7"]
        XCTAssertEqual(
            ReleaseVersion.evaluate(release: json, currentMarketing: "1.2.6"),
            .updateAvailable(latest: "1.2.7", htmlURL: URL(string: "https://github.com/guillebot/cryptomako/releases/tag/v1.2.7"))
        )
    }

    func testEvaluateSameOrOlderReleaseIsUpToDate() {
        XCTAssertEqual(ReleaseVersion.evaluate(release: ["tag_name": "v1.2.6"], currentMarketing: "1.2.6"), .upToDate(latest: "1.2.6"))
        XCTAssertEqual(ReleaseVersion.evaluate(release: ["tag_name": "v1.2.5"], currentMarketing: "1.2.6"), .upToDate(latest: "1.2.5"))
        // A dev build of the released version is not offered its own release.
        XCTAssertEqual(ReleaseVersion.evaluate(release: ["tag_name": "v1.2.6"], currentMarketing: "1.2.6-dev"), .upToDate(latest: "1.2.6"))
    }

    func testEvaluateWithoutTagIsNoRelease() {
        XCTAssertEqual(ReleaseVersion.evaluate(release: [:], currentMarketing: "1.2.6"), .noRelease)
        XCTAssertEqual(ReleaseVersion.evaluate(release: ["tag_name": ""], currentMarketing: "1.2.6"), .noRelease)
        XCTAssertEqual(ReleaseVersion.evaluate(release: ["message": "Not Found"], currentMarketing: "1.2.6"), .noRelease)
    }

    func testEvaluateBadHTMLURLStillOffersUpdate() {
        XCTAssertEqual(
            ReleaseVersion.evaluate(release: ["tag_name": "v9.0.0", "html_url": 42], currentMarketing: "1.2.6"),
            .updateAvailable(latest: "9.0.0", htmlURL: nil)
        )
    }

    /// Regression M5: a Linux/Windows-only release (v1.2.5 shipped no Mac build) is not offered on macOS.
    func testRegressionReleaseWithoutMacAssetIsNotOffered() throws {
        let json: [String: Any] = [
            "tag_name": "v1.2.5",
            "assets": [["name": "cryptomako_1.2.5_amd64.deb"], ["name": "CryptoMako-1.2.5-x64.msix"]],
        ]
        XCTAssertEqual(ReleaseVersion.evaluate(release: json, currentMarketing: "1.2.4"), .noRelease)
    }

    func testReleasesListPicksNewestWithMacDmg() {
        let releases: [[String: Any]] = [
            ["tag_name": "v1.2.9", "assets": [["name": "cryptomako_1.2.9_amd64.deb"]]],
            ["tag_name": "v1.2.8", "prerelease": true, "assets": [["name": "CryptoMako-1.2.8.dmg"]]],
            ["tag_name": "v1.2.7", "html_url": "https://example.com/r", "assets": [["name": "CryptoMako-1.2.7.dmg"], ["name": "x.zip"]]],
            ["tag_name": "v1.2.6", "assets": [["name": "CryptoMako-1.2.6.dmg"]]],
        ]
        XCTAssertEqual(
            ReleaseVersion.evaluate(releases: releases, currentMarketing: "1.2.6"),
            .updateAvailable(latest: "1.2.7", htmlURL: URL(string: "https://example.com/r"))
        )
        XCTAssertEqual(ReleaseVersion.evaluate(releases: releases, currentMarketing: "1.2.7"), .upToDate(latest: "1.2.7"))
        XCTAssertEqual(ReleaseVersion.evaluate(releases: [releases[0]], currentMarketing: "1.2.6"), .noRelease)
        XCTAssertEqual(ReleaseVersion.evaluate(releases: [], currentMarketing: "1.2.6"), .noRelease)
    }
}

/// Skips a regression test for a known, unfixed bug unless CRYPTOMAKO_KNOWN_BUGS=1.
func knownBug(_ id: String, _ what: String) throws {
    if ProcessInfo.processInfo.environment["CRYPTOMAKO_KNOWN_BUGS"] == nil {
        throw XCTSkip("known bug, see review \(id): \(what) (run with CRYPTOMAKO_KNOWN_BUGS=1)")
    }
}

/// Repo root, found from this file's path (Tests/CryptoMakoVaultTests/<file>).
let repoRoot = URL(fileURLWithPath: #filePath)
    .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()

func interopFixture(_ parts: String...) -> URL {
    parts.reduce(repoRoot.appendingPathComponent("fixtures/interop")) { $0.appendingPathComponent($1) }
}
