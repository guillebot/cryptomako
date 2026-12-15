import CryptoMakoS3
import CryptoMakoVault
import Foundation
import XCTest

/// Vaults created by the other platforms (fixtures/interop/<platform>/vault) must open on macOS.
final class InteropFixtureVaultTests: XCTestCase {
    private func unlock(_ platform: String) async throws -> VaultSession {
        let dir = interopFixture(platform)
        let pass = try String(contentsOf: dir.appendingPathComponent("PASSWORD.txt"), encoding: .utf8)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let store = DirectoryObjectStore(root: dir.appendingPathComponent("vault"))
        let location = VaultLocation(
            endpoint: URL(string: "http://127.0.0.1:9000")!,
            region: "us-east-1",
            bucket: "b",
            prefix: "",
            accessKey: "k"
        )
        return try await VaultSession.unlock(location: location, passphrase: pass, store: store)
    }

    private func checkGoldenTree(_ platform: String) async throws {
        let session = try await unlock(platform)
        let names = try await session.list(dirId: "").map(\.cleartextName)
        for name in ["hello.txt", "notes", "bin", VaultFixture.cafeName, VaultFixture.longName] {
            XCTAssertTrue(names.contains(name), "\(platform): missing \(name) in \(names)")
        }
        let hello = try await session.cat(cleartextPath: "/hello.txt")
        XCTAssertEqual(hello, VaultFixture.helloContents)
        let cafe = try await session.cat(cleartextPath: "/" + VaultFixture.cafeName)
        XCTAssertEqual(cafe, VaultFixture.cafeContents)
        let long = try await session.cat(cleartextPath: "/" + VaultFixture.longName)
        XCTAssertEqual(long, VaultFixture.longContents)
        let todo = try await session.cat(cleartextPath: "/notes/todo.md")
        XCTAssertEqual(todo, VaultFixture.todoContents)
        let png = try await session.cat(cleartextPath: "/bin/tiny.png")
        XCTAssertEqual(png, VaultFixture.tinyPNG)
    }

    func testLinuxVaultOpensOnMac() async throws {
        try await checkGoldenTree("linux")
    }

    func testMacVaultOpens() async throws {
        try await checkGoldenTree("macos")
    }

    /// Copied from cryptomako-ios fixtures/interop/ios (made by the iOS code path).
    func testIOSVaultOpensOnMac() async throws {
        try await checkGoldenTree("ios-vault")
    }

    /// Windows before 1.2.7 wrote encrypted names without base64 "=" padding.
    func testUnpaddedNamesVaultOpensOnMac() async throws {
        try await checkGoldenTree("unpadded-names")
    }
}
