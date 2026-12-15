import CryptoMakoS3
@testable import CryptoMakoVault
import Foundation
import XCTest

/// Windows CryptoMako before 1.2.7 wrote encrypted names as base64url without "="
/// padding. macOS must list, open, rename and delete those using the stored key.
final class UnpaddedCipherNameTests: XCTestCase {
    private var root: URL!
    private let pass = "unpadded-names-test"
    private let fm = FileManager.default

    override func setUpWithError() throws {
        root = fm.temporaryDirectory.appendingPathComponent("cm-unpadded-\(UUID().uuidString)")
        try VaultFixture.create(at: root, passphrase: pass)
    }

    override func tearDownWithError() throws {
        try? fm.removeItem(at: root)
    }

    private func unlock() async throws -> VaultSession {
        let location = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "b", prefix: "", accessKey: "k")
        return try await VaultSession.unlock(location: location, passphrase: pass, store: DirectoryObjectStore(root: root))
    }

    private func url(_ key: String) -> URL { root.appendingPathComponent(key) }

    private func node(_ s: VaultSession, _ name: String, dirId: String = "") async throws -> VaultNode {
        let all = try await s.list(dirId: dirId)
        return try XCTUnwrap(all.first { $0.cleartextName == name }, "\(name) not listed")
    }

    /// Moves a stored "<x>==.c9r" file/folder to its unpadded spelling.
    private func unpad(_ key: String) throws -> String {
        let twin = try XCTUnwrap(CipherNamePadding.twinKey(key))
        XCTAssertTrue(key.contains("="), "fixture name should need padding: \(key)")
        try fm.moveItem(at: url(key), to: url(twin))
        return twin
    }

    func testPaddingHelpers() {
        XCTAssertEqual(CipherNamePadding.padded("3J-eFA2amSk9v6sUF8kqxP4w1T4v9LY"), "3J-eFA2amSk9v6sUF8kqxP4w1T4v9LY=")
        XCTAssertEqual(CipherNamePadding.padded("abcdef"), "abcdef==")
        XCTAssertEqual(CipherNamePadding.padded("abcd"), "abcd")
        XCTAssertEqual(CipherNamePadding.unpadded("abcdef=="), "abcdef")
        XCTAssertEqual(CipherNamePadding.twinKey("d/AB/CD/abcdef==.c9r"), "d/AB/CD/abcdef.c9r")
        XCTAssertEqual(CipherNamePadding.twinKey("d/AB/CD/abcdef.c9r"), "d/AB/CD/abcdef==.c9r")
        XCTAssertNil(CipherNamePadding.twinKey("d/AB/CD/abcd.c9r"))
        XCTAssertNil(CipherNamePadding.twinKey("d/AB/CD/x.c9s/contents.c9r"))
    }

    func testUnpaddedFileIsListedOpenedAndDeletedByItsStoredKey() async throws {
        let s0 = try await unlock()
        let stored = try unpad(try await node(s0, "hello.txt").ciphertextKey)

        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        XCTAssertEqual(hello.ciphertextKey, stored, "must use the key that exists in the bucket")
        let data = try await s.cat(cleartextPath: "/hello.txt")
        XCTAssertEqual(data, VaultFixture.helloContents)

        try await s.deleteFile(node: hello)
        XCTAssertFalse(fm.fileExists(atPath: url(stored).path))
        XCTAssertFalse(fm.fileExists(atPath: url(CipherNamePadding.twinKey(stored)!).path), "no re-padded key may be created")
        let after = try await s.list(dirId: "")
        XCTAssertFalse(after.contains { $0.cleartextName == "hello.txt" })
    }

    func testUnpaddedDirectoryIsFound() async throws {
        let s0 = try await unlock()
        let bin = try await node(s0, "bin")
        let folderKey = String(bin.ciphertextKey.dropLast("/dir.c9r".count))
        _ = try unpad(folderKey)
        let s = try await unlock()
        let id = try await s.existingDirectoryId(parentDirId: "", cleartextName: "bin")
        XCTAssertEqual(id, bin.dirId)
        let png = try await s.cat(cleartextPath: "/bin/tiny.png")
        XCTAssertEqual(png, VaultFixture.tinyPNG)
    }

    /// Windows shortened the unpadded long name, so the .c9s hash is over the unpadded
    /// name: readers must use the stored name.c9s, not recompute the hash.
    func testLongNameShortenedFromUnpaddedNameReadsStoredNameC9s() async throws {
        let s0 = try await unlock()
        let long = try await node(s0, VaultFixture.longName)
        XCTAssertTrue(long.cipherName.hasSuffix(".c9s"))
        let oldFolder = String(long.ciphertextKey.dropLast("contents.c9r".count))
        let parentPrefix = String(oldFolder.dropLast(long.cipherName.count + 1))
        let storedLong = try String(contentsOf: url(oldFolder + "name.c9s"), encoding: .utf8)
        XCTAssertTrue(storedLong.contains("="))
        let unpaddedLong = CipherNamePadding.unpadded(String(storedLong.dropLast(4))) + ".c9r"
        let newFolder = parentPrefix + DirLayout.shortenedName(ciphertextFileName: unpaddedLong) + "/"
        XCTAssertNotEqual(newFolder, oldFolder)
        try fm.moveItem(at: url(oldFolder), to: url(newFolder))
        try Data(unpaddedLong.utf8).write(to: url(newFolder + "name.c9s"))

        let s = try await unlock()
        let node = try await node(s, VaultFixture.longName)
        XCTAssertEqual(node.ciphertextKey, newFolder + "contents.c9r")
        let data = try await s.cat(cleartextPath: "/" + VaultFixture.longName)
        XCTAssertEqual(data, VaultFixture.longContents)
        try await s.deleteFile(node: node)
        XCTAssertFalse(fm.fileExists(atPath: url(newFolder + "contents.c9r").path))
    }

    func testPaddedAndUnpaddedTwinsShowOnceNewestWins() async throws {
        let s0 = try await unlock()
        let padded = try await node(s0, "hello.txt").ciphertextKey
        let notes = try await node(s0, "notes")
        let notesId = try XCTUnwrap(notes.dirId)
        let todoKey = try await node(s0, "todo.md", dirId: notesId).ciphertextKey
        let twin = try XCTUnwrap(CipherNamePadding.twinKey(padded))
        // Content encryption is not bound to the name: todo.md's ciphertext opens as hello.txt.
        try fm.copyItem(at: url(todoKey), to: url(twin))
        let old = Date(timeIntervalSinceNow: -3600)
        try fm.setAttributes([.modificationDate: old], ofItemAtPath: url(padded).path)

        let s = try await unlock()
        let listed = try await s.list(dirId: "").filter { $0.cleartextName == "hello.txt" }
        XCTAssertEqual(listed.count, 1)
        XCTAssertEqual(listed.first?.ciphertextKey, twin)
        let data = try await s.cat(cleartextPath: "/hello.txt")
        XCTAssertEqual(data, VaultFixture.todoContents)

        // Deleting the file removes both spellings, so the older one can't come back.
        try await s.deleteFile(node: try XCTUnwrap(listed.first))
        XCTAssertFalse(fm.fileExists(atPath: url(padded).path))
        XCTAssertFalse(fm.fileExists(atPath: url(twin).path))
    }
}
