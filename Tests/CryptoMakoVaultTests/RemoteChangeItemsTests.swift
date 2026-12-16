@testable import CryptoMakoFileProvider
import CryptoMakoShared
@testable import CryptoMakoVault
import FileProvider
import XCTest

/// Folder listing → items → ledger versions, as the working-set poll computes them.
final class RemoteChangeItemsTests: XCTestCase {
    let root = ""

    private func file(_ cipher: String, _ name: String, eTag: String, size: Int64 = 100) -> VaultNode {
        VaultNode(cleartextName: name, kind: .file, cipherName: cipher, parentDirId: root,
                  dirId: nil, ciphertextKey: "k/\(cipher)", size: size, eTag: eTag)
    }

    private func dir(_ cipher: String, _ name: String, dirId: String) -> VaultNode {
        VaultNode(cleartextName: name, kind: .directory, cipherName: cipher, parentDirId: root,
                  dirId: dirId, ciphertextKey: "", size: nil, eTag: nil)
    }

    func testRootItemsAndVersions() {
        let nodes = [
            file("aaaa=.c9r", "notes.txt", eTag: "e1"),
            dir("3J-eFA2amSk9v6sUF8kqxP4w1T4v9LY=.c9r", "MONSTER", dirId: "NEW-MONSTER-ID"),
            VaultNode(cleartextName: "link", kind: .symlink, cipherName: "s.c9r", parentDirId: root,
                      dirId: nil, ciphertextKey: "k/s", size: 1, eTag: "x"),
        ]
        let items = VaultEnumerator.items(for: nodes, dirId: root, containerIdentifier: .rootContainer)
        XCTAssertEqual(items.count, 2, "symlinks are not shown")
        XCTAssertTrue(items.allSatisfy { $0.parentItemIdentifier == .rootContainer })
        let map = RemoteChangeTracker.children(of: items)
        let dirID = ItemID.directory(dirId: "NEW-MONSTER-ID", parentDirId: root).rawValue
        XCTAssertEqual(map[dirID], RemoteChangeDiff.directoryVersion(name: "MONSTER"))
        let fileID = ItemID.node(nodes[0]).rawValue
        XCTAssertEqual(map[fileID], RemoteChangeDiff.fileVersion(name: "notes.txt", eTag: "e1", size: 100))
    }

    func testStaleFolderFromBeforeAWipeIsDeletedAndTheNewOneAdded() {
        // Before the wipe Finder had MONSTER under its old (unpadded, other dirId) entry.
        let oldID = ItemID.directory(dirId: "OLD-MONSTER-ID", parentDirId: root).rawValue
        let known = [oldID: RemoteChangeDiff.directoryVersion(name: "MONSTER")]
        let items = VaultEnumerator.items(
            for: [dir("3J-eFA2amSk9v6sUF8kqxP4w1T4v9LY=.c9r", "MONSTER", dirId: "NEW-MONSTER-ID")],
            dirId: root, containerIdentifier: .rootContainer
        )
        let d = RemoteChangeDiff.diff(known: known, current: RemoteChangeTracker.children(of: items))
        XCTAssertEqual(d.deleted, [oldID])
        XCTAssertEqual(d.upserted, [ItemID.directory(dirId: "NEW-MONSTER-ID", parentDirId: root).rawValue])
    }

    func testEditedFileIsAnUpdate() {
        let before = VaultEnumerator.items(for: [file("aaaa=.c9r", "a.txt", eTag: "e1")], dirId: root, containerIdentifier: .rootContainer)
        let after = VaultEnumerator.items(for: [file("aaaa=.c9r", "a.txt", eTag: "e2", size: 140)], dirId: root, containerIdentifier: .rootContainer)
        let d = RemoteChangeDiff.diff(known: RemoteChangeTracker.children(of: before), current: RemoteChangeTracker.children(of: after))
        XCTAssertEqual(d.upserted, [after[0].itemIdentifier.rawValue])
        XCTAssertTrue(d.deleted.isEmpty)
    }

    func testTrackerRecordsEnumerationAndPersists() async throws {
        let dirURL = FileManager.default.temporaryDirectory.appendingPathComponent("rct-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dirURL) }
        let url = dirURL.appendingPathComponent("fileprovider-remote-changes-x.json")
        let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier("test"), displayName: "CryptoMako - Test")
        let tracker = RemoteChangeTracker(domain: domain, url: url)
        let items = VaultEnumerator.items(for: [file("aaaa=.c9r", "a.txt", eTag: "e1")], dirId: root, containerIdentifier: .rootContainer)
        await tracker.recordEnumeration(dirId: root, containerId: .rootContainer, items: items)
        let saved = try XCTUnwrap(RemoteChangeLedger.load(from: url))
        XCTAssertEqual(saved.dirs[root]?.children.count, 1)
        XCTAssertFalse(saved.seeded)
        // First ask after an upgrade: seed (re-import) exactly once.
        let first = await tracker.claimSeeding(anchorKind: .legacy)
        let second = await tracker.claimSeeding(anchorKind: .legacy)
        XCTAssertTrue(first)
        XCTAssertFalse(second)
        // An anchor from another ledger means the system's copy predates ours.
        let other = await tracker.claimSeeding(anchorKind: .otherEpoch)
        XCTAssertTrue(other)
        // Passes are throttled and commit the new listing.
        let plan = await tracker.beginPass(force: false)
        XCTAssertEqual(plan?.directories.map(\.dirId), [root])
        let again = await tracker.beginPass(force: true)
        XCTAssertNil(again, "one pass at a time")
        let anchorBefore = await tracker.anchor
        let next = await tracker.endPass(listed: [root: ("NSFileProviderRootContainerItemIdentifier", [:])], forgotten: [], changed: true, failures: 0, startedAt: plan!.startedAt)
        XCTAssertNotEqual(next, anchorBefore, "reported changes move the anchor")
        let throttled = await tracker.beginPass(force: false)
        XCTAssertNil(throttled, "a ping right after a pass is a no-op")
        XCTAssertEqual(RemoteChangeLedger.load(from: url)?.dirs[root]?.children, [:])
    }
}
