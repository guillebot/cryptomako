import CryptoMakoS3
@testable import CryptoMakoVault
import Foundation
import XCTest

/// Stock Cryptomator writes .c9s folder names padded (27 chars + "="). CryptoMako wrote
/// them unpadded before 1.2.8 and writes them padded since. Both spellings must list,
/// open and delete on macOS.
final class PaddedC9sFolderTests: XCTestCase {
    private var root: URL!
    private let pass = "padded-c9s-test"
    private let fm = FileManager.default

    override func setUpWithError() throws {
        root = fm.temporaryDirectory.appendingPathComponent("cm-c9s-\(UUID().uuidString)")
        try VaultFixture.create(at: root, passphrase: pass)
    }

    override func tearDownWithError() throws { try? fm.removeItem(at: root) }

    private func unlock() async throws -> VaultSession {
        let location = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "b", prefix: "", accessKey: "k")
        return try await VaultSession.unlock(location: location, passphrase: pass, store: DirectoryObjectStore(root: root))
    }

    private func longNode(_ s: VaultSession) async throws -> VaultNode {
        let all = try await s.list(dirId: "")
        return try XCTUnwrap(all.first { $0.cleartextName == VaultFixture.longName })
    }

    func testPaddedC9sFolderListsOpensAndDeletes() async throws {
        let s0 = try await unlock()
        let long = try await longNode(s0)
        let hash = String(long.cipherName.dropLast(4))
        XCTAssertTrue(hash.hasSuffix("="), "1.2.8 writes padded .c9s names like Cryptomator")
        let newFolder = String(long.ciphertextKey.dropLast("contents.c9r".count))

        let s = try await unlock()
        let node = try await longNode(s)
        XCTAssertEqual(node.ciphertextKey, newFolder + "contents.c9r")
        let data = try await s.cat(cleartextPath: "/" + VaultFixture.longName)
        XCTAssertEqual(data, VaultFixture.longContents)
        try await s.deleteFile(node: node)
        XCTAssertFalse(fm.fileExists(atPath: root.appendingPathComponent(newFolder + "contents.c9r").path))
    }
}
