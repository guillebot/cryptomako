import CryptoMakoS3
@testable import CryptoMakoFileProvider
@testable import CryptoMakoVault
import FileProvider
import XCTest

/// 1.2.13: createItem links to an item that already exists remotely instead of
/// failing forever (Studio "Backups" / "delte me test" stuck as pending imports).
final class ExistingItemLinkTests: XCTestCase {
    private func tempFile(_ text: String) throws -> URL {
        let u = FileManager.default.temporaryDirectory.appendingPathComponent("eil-\(UUID().uuidString)")
        try Data(text.utf8).write(to: u)
        return u
    }

    private func openVault() async throws -> VaultSession {
        let store = InMemoryStore(objects: [:])
        let loc = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: "", accessKey: "k")
        _ = try await VaultCreator.create(store: store, location: loc, passphrase: "correct horse battery")
        return try await VaultSession.unlock(location: loc, passphrase: "correct horse battery", store: store)
    }

    func testFolderAlreadyExistsLinksToTheExistingFolder() async throws {
        let s = try await openVault()
        let backups = try await s.createDirectory(parentDirId: "", cleartextName: "Backups")
        _ = try await s.createDirectory(parentDirId: backups.dirId!, cleartextName: "2026")
        do {
            _ = try await s.createDirectory(parentDirId: "", cleartextName: "Backups")
            XCTFail("expected alreadyExists")
        } catch VaultError.alreadyExists {}
        let linked = try await ExistingItemLink.existingDirectory(session: s, parentDirId: "", name: "Backups")
        XCTAssertEqual(linked?.dirId, backups.dirId)
        // Children of the linked folder can be listed.
        let children = try await s.list(dirId: linked!.dirId!)
        XCTAssertEqual(children.map(\.cleartextName), ["2026"])
        // Nothing duplicated remotely.
        let rootNames = try await s.list(dirId: "").map(\.cleartextName)
        XCTAssertEqual(rootNames, ["Backups"])
    }

    func testFolderNameTakenByAFileIsNotLinked() async throws {
        let s = try await openVault()
        let f = try tempFile("x"); defer { try? FileManager.default.removeItem(at: f) }
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "Backups", contentsURL: f, condition: .ifNoneMatch)
        let linked = try await ExistingItemLink.existingDirectory(session: s, parentDirId: "", name: "Backups")
        XCTAssertNil(linked)
    }

    func testMissingNameIsNotLinked() async throws {
        let s = try await openVault()
        let linked = try await ExistingItemLink.existingDirectory(session: s, parentDirId: "", name: "nope")
        XCTAssertNil(linked)
    }

    func testFileWithSameContentLinksAndKeepsRemoteContent() async throws {
        let s = try await openVault()
        let f = try tempFile("same bytes"); defer { try? FileManager.default.removeItem(at: f) }
        let remote = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "a.txt", contentsURL: f, condition: .ifNoneMatch)
        let linked = try await ExistingItemLink.existingFileIfSameContent(session: s, parentDirId: "", name: "a.txt", contentsURL: f)
        XCTAssertEqual(linked?.ciphertextKey, remote.ciphertextKey)
            }

    func testFileWithDifferentContentIsNotLinkedAndRemoteIsUntouched() async throws {
        let s = try await openVault()
        let remoteFile = try tempFile("remote"); defer { try? FileManager.default.removeItem(at: remoteFile) }
        let local = try tempFile("local differs"); defer { try? FileManager.default.removeItem(at: local) }
        let remote = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "a.txt", contentsURL: remoteFile, condition: .ifNoneMatch)
        let linked = try await ExistingItemLink.existingFileIfSameContent(session: s, parentDirId: "", name: "a.txt", contentsURL: local)
        XCTAssertNil(linked, "different content must fall back to a conflict copy")
        let after = try await s.list(dirId: "").first { $0.cleartextName == "a.txt" }
        XCTAssertEqual(after?.ciphertextKey, remote.ciphertextKey, "remote content never overwritten")
        let out = FileManager.default.temporaryDirectory.appendingPathComponent("eil-out-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: out) }
        try await s.fetch(node: after!, to: out)
        XCTAssertEqual(try String(contentsOf: out, encoding: .utf8), "remote")
    }

    func testFileNameTakenByAFolderIsNotLinked() async throws {
        let s = try await openVault()
        _ = try await s.createDirectory(parentDirId: "", cleartextName: "d")
        let f = try tempFile(""); defer { try? FileManager.default.removeItem(at: f) }
        let linked = try await ExistingItemLink.existingFileIfSameContent(session: s, parentDirId: "", name: "d", contentsURL: f)
        XCTAssertNil(linked)
    }

    func testNoReimportWhileLocked() {
        XCTAssertFalse(ReimportGuard.mayReimport(sessionAvailable: false))
        XCTAssertTrue(ReimportGuard.mayReimport(sessionAvailable: true))
    }

    func testSeedingStaysUnclaimedWhenNotClaimed() async throws {
        let dirURL = FileManager.default.temporaryDirectory.appendingPathComponent("rg-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dirURL) }
        let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier("test-rg"), displayName: "Test")
        let tracker = RemoteChangeTracker(domain: domain, url: dirURL.appendingPathComponent("l.json"))
        // A locked pass does not call claimSeeding, so the first unlocked pass still seeds.
        if ReimportGuard.mayReimport(sessionAvailable: false) { _ = await tracker.claimSeeding(anchorKind: .legacy) }
        let seeded = await tracker.claimSeeding(anchorKind: .legacy)
        XCTAssertTrue(seeded)
    }
}
