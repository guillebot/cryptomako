import CryptoMakoS3
import CryptoMakoShared
@testable import CryptoMakoFileProvider
@testable import CryptoMakoVault
import FileProvider
import XCTest

/// Finder integration coverage (tests/finder-integration): the vault operations and
/// mappings behind createItem / modifyItem / deleteItem, enumeration, remote changes,
/// Finder naming, Spotlight hiding, import/export and trash / conflict naming.
/// The File Provider callbacks themselves need macOS to call them; those run in the
/// opt-in end-to-end harness (scripts/finder-e2e.sh).
final class FinderIntegrationTests: XCTestCase {
    private func tempFile(_ text: String) throws -> URL {
        let u = FileManager.default.temporaryDirectory.appendingPathComponent("fit-\(UUID().uuidString)")
        try Data(text.utf8).write(to: u)
        return u
    }

    private func openVault() async throws -> VaultSession {
        let store = InMemoryStore(objects: [:])
        let loc = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: "", accessKey: "k")
        _ = try await VaultCreator.create(store: store, location: loc, passphrase: "correct horse battery")
        return try await VaultSession.unlock(location: loc, passphrase: "correct horse battery", store: store)
    }

    private func names(_ s: VaultSession, _ dirId: String = "") async throws -> [String] {
        try await s.list(dirId: dirId).map(\.cleartextName).sorted()
    }

    private func content(_ s: VaultSession, _ node: VaultNode) async throws -> String {
        let out = FileManager.default.temporaryDirectory.appendingPathComponent("fit-out-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: out) }
        try await s.fetch(node: node, to: out)
        return try String(contentsOf: out, encoding: .utf8)
    }

    // MARK: createItem

    func testCreateFolderAndFileThenListThem() async throws {
        let s = try await openVault()
        let docs = try await s.createDirectory(parentDirId: "", cleartextName: "Docs")
        let f = try tempFile("hello"); defer { try? FileManager.default.removeItem(at: f) }
        let n = try await s.createOrOverwriteFile(parentDirId: docs.dirId!, cleartextName: "a.txt", contentsURL: f, condition: .ifNoneMatch)
        let root = try await names(s)
        XCTAssertEqual(root, ["Docs"])
        let inside = try await names(s, docs.dirId!)
        XCTAssertEqual(inside, ["a.txt"])
        let text = try await content(s, n)
        XCTAssertEqual(text, "hello")
    }

    func testCreateFileWithTakenNameIsAConflictAndKeepsRemote() async throws {
        let s = try await openVault()
        let a = try tempFile("first"); defer { try? FileManager.default.removeItem(at: a) }
        let b = try tempFile("second"); defer { try? FileManager.default.removeItem(at: b) }
        let remote = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "a.txt", contentsURL: a, condition: .ifNoneMatch)
        do {
            _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "a.txt", contentsURL: b, condition: .ifNoneMatch)
            XCTFail("expected conflict")
        } catch VaultError.conflict {}
        let kept = try await s.list(dirId: "").first { $0.cleartextName == "a.txt" }!
        XCTAssertEqual(kept.ciphertextKey, remote.ciphertextKey)
        let text = try await content(s, kept)
        XCTAssertEqual(text, "first")
        // Not the same item, so createItem falls back to a conflict copy, never an overwrite.
        let link = try await ExistingItemLink.existingFileIfSameContent(session: s, parentDirId: "", name: "a.txt", contentsURL: b)
        XCTAssertNil(link)
        let copy = try await s.saveConflictCopy(parentDirId: "", originalName: "a.txt", contentsURL: b)
        XCTAssertNotEqual(copy.cleartextName, "a.txt")
        XCTAssertTrue(copy.cleartextName.hasPrefix("a"))
        let all = try await names(s)
        XCTAssertEqual(all.count, 2)
        let copyText = try await content(s, copy)
        XCTAssertEqual(copyText, "second")
    }

    func testAlreadyExistsFolderLinksAndItsChildrenEnumerate() async throws {
        let s = try await openVault()
        let backups = try await s.createDirectory(parentDirId: "", cleartextName: "Backups")
        let monster = try await s.createDirectory(parentDirId: backups.dirId!, cleartextName: "MONSTER")
        _ = try await s.createDirectory(parentDirId: monster.dirId!, cleartextName: "deep")
        do {
            _ = try await s.createDirectory(parentDirId: "", cleartextName: "Backups")
            XCTFail("expected alreadyExists")
        } catch VaultError.alreadyExists {}
        let linked = try await ExistingItemLink.existingDirectory(session: s, parentDirId: "", name: "Backups")
        XCTAssertEqual(linked?.dirId, backups.dirId)
        let children = try await names(s, linked!.dirId!)
        XCTAssertEqual(children, ["MONSTER"])
        let grand = try await names(s, monster.dirId!)
        XCTAssertEqual(grand, ["deep"])
    }

    func testNestedFolderAlreadyExistsLinksInsideItsParent() async throws {
        let s = try await openVault()
        let top = try await s.createDirectory(parentDirId: "", cleartextName: "top")
        let sub = try await s.createDirectory(parentDirId: top.dirId!, cleartextName: "delte me test")
        let linked = try await ExistingItemLink.existingDirectory(session: s, parentDirId: top.dirId!, name: "delte me test")
        XCTAssertEqual(linked?.dirId, sub.dirId)
        // Same name at the root is a different place: nothing to link.
        let rootLink = try await ExistingItemLink.existingDirectory(session: s, parentDirId: "", name: "delte me test")
        XCTAssertNil(rootLink)
    }

    // MARK: modifyItem

    func testRenameFileInPlaceKeepsContent() async throws {
        let s = try await openVault()
        let f = try tempFile("payload"); defer { try? FileManager.default.removeItem(at: f) }
        let n = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "old.txt", contentsURL: f, condition: .ifNoneMatch)
        let r = try await s.rename(n, toParentDirId: "", newName: "new.txt")
        XCTAssertEqual(r.cleartextName, "new.txt")
        let all = try await names(s)
        XCTAssertEqual(all, ["new.txt"])
        let text = try await content(s, r)
        XCTAssertEqual(text, "payload")
    }

    func testRenameFolderInPlaceKeepsChildrenAndDirId() async throws {
        let s = try await openVault()
        let d = try await s.createDirectory(parentDirId: "", cleartextName: "Before")
        _ = try await s.createDirectory(parentDirId: d.dirId!, cleartextName: "child")
        let r = try await s.rename(d, toParentDirId: "", newName: "After")
        XCTAssertEqual(r.dirId, d.dirId, "folder identity is its dirId")
        let all = try await names(s)
        XCTAssertEqual(all, ["After"])
        let kids = try await names(s, r.dirId!)
        XCTAssertEqual(kids, ["child"])
    }

    func testMoveFileAndFolderBetweenFolders() async throws {
        let s = try await openVault()
        let a = try await s.createDirectory(parentDirId: "", cleartextName: "A")
        let b = try await s.createDirectory(parentDirId: "", cleartextName: "B")
        let f = try tempFile("m"); defer { try? FileManager.default.removeItem(at: f) }
        let file = try await s.createOrOverwriteFile(parentDirId: a.dirId!, cleartextName: "f.txt", contentsURL: f, condition: .ifNoneMatch)
        let sub = try await s.createDirectory(parentDirId: a.dirId!, cleartextName: "sub")
        _ = try await s.createDirectory(parentDirId: sub.dirId!, cleartextName: "leaf")
        let movedFile = try await s.rename(file, toParentDirId: b.dirId!, newName: "f.txt")
        let movedDir = try await s.rename(sub, toParentDirId: b.dirId!, newName: "sub")
        let inA = try await names(s, a.dirId!)
        XCTAssertEqual(inA, [])
        let inB = try await names(s, b.dirId!)
        XCTAssertEqual(inB, ["f.txt", "sub"])
        XCTAssertEqual(movedFile.parentDirId, b.dirId!)
        let leaf = try await names(s, movedDir.dirId!)
        XCTAssertEqual(leaf, ["leaf"])
    }

    func testRenameOntoExistingNameIsRefusedLikeFilenameCollision() async throws {
        let s = try await openVault()
        let f = try tempFile("x"); defer { try? FileManager.default.removeItem(at: f) }
        let a = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "a.txt", contentsURL: f, condition: .ifNoneMatch)
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "b.txt", contentsURL: f, condition: .ifNoneMatch)
        do {
            _ = try await s.rename(a, toParentDirId: "", newName: "b.txt")
            XCTFail("expected alreadyExists, which modifyItem maps to filenameCollision")
        } catch VaultError.alreadyExists {}
        let all = try await names(s)
        XCTAssertEqual(all, ["a.txt", "b.txt"])
        // modifyItem maps it to the File Provider collision error.
    }

    func testEditContentsReplacesInPlace() async throws {
        let s = try await openVault()
        let f = try tempFile("v1"); defer { try? FileManager.default.removeItem(at: f) }
        let n = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "e.txt", contentsURL: f, condition: .ifNoneMatch)
        let g = try tempFile("v2 longer"); defer { try? FileManager.default.removeItem(at: g) }
        let u = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "e.txt", contentsURL: g, existing: n, condition: .none)
        let text = try await content(s, u)
        XCTAssertEqual(text, "v2 longer")
        let all = try await names(s)
        XCTAssertEqual(all, ["e.txt"])
    }

    // MARK: deleteItem and trash

    func testDeleteFileAndFolderRecursively() async throws {
        let s = try await openVault()
        let f = try tempFile("x"); defer { try? FileManager.default.removeItem(at: f) }
        let n = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "gone.txt", contentsURL: f, condition: .ifNoneMatch)
        let d = try await s.createDirectory(parentDirId: "", cleartextName: "goneDir")
        _ = try await s.createOrOverwriteFile(parentDirId: d.dirId!, cleartextName: "inner.txt", contentsURL: f, condition: .ifNoneMatch)
        let keep = try await s.createDirectory(parentDirId: "", cleartextName: "keep")
        try await s.deleteFile(node: n)
        try await s.deleteDirectory(node: d, recursive: true, onProgress: nil)
        let all = try await names(s)
        XCTAssertEqual(all, ["keep"])
        XCTAssertEqual(keep.cleartextName, "keep")
    }

    func testTrashMovesIntoVaultTrashAndKeepsContent() async throws {
        let s = try await openVault()
        let f = try tempFile("trashed"); defer { try? FileManager.default.removeItem(at: f) }
        let n = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "t.txt", contentsURL: f, condition: .ifNoneMatch)
        let moved = try await s.moveToVaultTrash(n)
        let root = try await names(s)
        XCTAssertFalse(root.contains("t.txt"))
        XCTAssertEqual(root.count, 1, "only the trash folder remains at the root")
        let trash = try await s.list(dirId: "").first!
        XCTAssertEqual(trash.kind, .directory)
        let inside = try await names(s, trash.dirId!)
        XCTAssertEqual(inside, [moved.cleartextName])
        let text = try await content(s, moved)
        XCTAssertEqual(text, "trashed")
    }

    func testTrashTwiceKeepsBothCopies() async throws {
        let s = try await openVault()
        let f = try tempFile("1"); defer { try? FileManager.default.removeItem(at: f) }
        let a = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "dup.txt", contentsURL: f, condition: .ifNoneMatch)
        _ = try await s.moveToVaultTrash(a)
        let b = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "dup.txt", contentsURL: f, condition: .ifNoneMatch)
        _ = try await s.moveToVaultTrash(b)
        let trash = try await s.list(dirId: "").first { $0.kind == .directory }!
        let inside = try await names(s, trash.dirId!)
        XCTAssertEqual(inside.count, 2, "second trash of the same name must not overwrite the first")
    }

    func testConflictCopyNamesDoNotCollide() async throws {
        let s = try await openVault()
        let f = try tempFile("base"); defer { try? FileManager.default.removeItem(at: f) }
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "c.txt", contentsURL: f, condition: .ifNoneMatch)
        let c1 = try await s.saveConflictCopy(parentDirId: "", originalName: "c.txt", contentsURL: f)
        let c2 = try await s.saveConflictCopy(parentDirId: "", originalName: "c.txt", contentsURL: f)
        XCTAssertNotEqual(c1.cleartextName, c2.cleartextName)
        XCTAssertNotEqual(c1.cleartextName, "c.txt")
        let all = try await names(s)
        XCTAssertEqual(all.count, 3)
    }

    // MARK: enumeration

    func testRootAndNestedEnumerationItemsHaveRightParents() async throws {
        let s = try await openVault()
        let l1 = try await s.createDirectory(parentDirId: "", cleartextName: "L1")
        let l2 = try await s.createDirectory(parentDirId: l1.dirId!, cleartextName: "L2")
        let f = try tempFile("n"); defer { try? FileManager.default.removeItem(at: f) }
        _ = try await s.createOrOverwriteFile(parentDirId: l2.dirId!, cleartextName: "leaf.txt", contentsURL: f, condition: .ifNoneMatch)
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "root.txt", contentsURL: f, condition: .ifNoneMatch)

        let rootItems = VaultEnumerator.items(for: try await s.list(dirId: ""), dirId: "", containerIdentifier: .rootContainer)
        XCTAssertEqual(rootItems.map(\.filename).sorted(), ["L1", "root.txt"])
        XCTAssertTrue(rootItems.allSatisfy { $0.parentItemIdentifier == .rootContainer })

        let l1ID = ItemID.directory(dirId: l1.dirId!, parentDirId: "")
        let l1Items = VaultEnumerator.items(for: try await s.list(dirId: l1.dirId!), dirId: l1.dirId!, containerIdentifier: l1ID)
        XCTAssertEqual(l1Items.map(\.filename), ["L2"])
        XCTAssertEqual(l1Items[0].parentItemIdentifier, l1ID)

        let l2ID = ItemID.directory(dirId: l2.dirId!, parentDirId: l1.dirId!)
        let l2Items = VaultEnumerator.items(for: try await s.list(dirId: l2.dirId!), dirId: l2.dirId!, containerIdentifier: l2ID)
        XCTAssertEqual(l2Items.map(\.filename), ["leaf.txt"])
        XCTAssertEqual(l2Items[0].parentItemIdentifier, l2ID)
        // Identifiers round-trip through parse.
        guard case .directory(let parsedDir, _)? = ItemID.parse(l2Items[0].parentItemIdentifier) else {
            return XCTFail("parent identifier does not parse as a directory")
        }
        XCTAssertEqual(parsedDir, l2.dirId!)
    }

    func testEnumerationSkipsNothingForUnicodeAndSpaces() async throws {
        let s = try await openVault()
        for n in ["con espacios", "ñandú", "日本語", "dot.name.txt"] {
            _ = try await s.createDirectory(parentDirId: "", cleartextName: n)
        }
        let items = VaultEnumerator.items(for: try await s.list(dirId: ""), dirId: "", containerIdentifier: .rootContainer)
        XCTAssertEqual(Set(items.map(\.filename)), ["con espacios", "ñandú", "日本語", "dot.name.txt"])
        XCTAssertEqual(Set(items.map(\.itemIdentifier)).count, 4)
    }

    // MARK: working set after a remote update

    func testWorkingSetReportsRemoteAddEditDeleteAndRename() async throws {
        let s = try await openVault()
        let f = try tempFile("v1"); defer { try? FileManager.default.removeItem(at: f) }
        let edited = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "edit.txt", contentsURL: f, condition: .ifNoneMatch)
        let deleted = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "delete.txt", contentsURL: f, condition: .ifNoneMatch)
        let renamed = try await s.createDirectory(parentDirId: "", cleartextName: "before")
        func snapshot() async throws -> [String: String] {
            let items = VaultEnumerator.items(for: try await s.list(dirId: ""), dirId: "", containerIdentifier: .rootContainer)
            return RemoteChangeTracker.children(of: items)
        }
        let known = try await snapshot()
        XCTAssertEqual(known.count, 3)

        // Another device changes the vault.
        let g = try tempFile("v2 changed"); defer { try? FileManager.default.removeItem(at: g) }
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "edit.txt", contentsURL: g, existing: edited, condition: .none)
        try await s.deleteFile(node: deleted)
        _ = try await s.rename(renamed, toParentDirId: "", newName: "after")
        _ = try await s.createDirectory(parentDirId: "", cleartextName: "brand new")

        let current = try await snapshot()
        let d = RemoteChangeDiff.diff(known: known, current: current)
        let items = VaultEnumerator.items(for: try await s.list(dirId: ""), dirId: "", containerIdentifier: .rootContainer)
        func id(_ name: String) -> String { items.first { $0.filename == name }!.itemIdentifier.rawValue }
        XCTAssertTrue(d.upserted.contains(id("edit.txt")), "edited file is an update")
        XCTAssertTrue(d.upserted.contains(id("brand new")), "new folder is added")
        // A folder keeps its identifier (its dirId) across a rename: reported as an update.
        XCTAssertTrue(d.upserted.contains(id("after")), "renamed folder shows under its new name")
        XCTAssertEqual(d.deleted, [ItemID.node(deleted).rawValue], "only the deleted file is removed")
        XCTAssertTrue(d.deleted.contains(ItemID.node(deleted).rawValue))

        // Nothing changed since: empty diff.
        let again = try await snapshot()
        XCTAssertTrue(RemoteChangeDiff.diff(known: current, current: again).isEmpty)
    }

    func testNestedRemoteChangeIsSeenInThatFolder() async throws {
        let s = try await openVault()
        let d = try await s.createDirectory(parentDirId: "", cleartextName: "Backups")
        func snapshot() async throws -> [String: String] {
            let cid = ItemID.directory(dirId: d.dirId!, parentDirId: "")
            return RemoteChangeTracker.children(of: VaultEnumerator.items(for: try await s.list(dirId: d.dirId!), dirId: d.dirId!, containerIdentifier: cid))
        }
        let known = try await snapshot()
        _ = try await s.createDirectory(parentDirId: d.dirId!, cleartextName: "MONSTER")
        let diff = RemoteChangeDiff.diff(known: known, current: try await snapshot())
        XCTAssertEqual(diff.upserted.count, 1)
        XCTAssertTrue(diff.deleted.isEmpty)
    }

    // MARK: re-import / seeding guard

    func testSeedingIsNotClaimedWhileLockedSoUnlockedPassStillSeeds() async throws {
        let dirURL = FileManager.default.temporaryDirectory.appendingPathComponent("fit-rg-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dirURL) }
        let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier("cryptomako.fit"), displayName: "Fit")
        let tracker = RemoteChangeTracker(domain: domain, url: dirURL.appendingPathComponent("l.json"))
        for _ in 0..<3 where ReimportGuard.mayReimport(sessionAvailable: false) {
            _ = await tracker.claimSeeding(anchorKind: .legacy)
        }
        XCTAssertFalse(RemoteChangeLedger.load(from: dirURL.appendingPathComponent("l.json"))?.seeded ?? false)
        let seeded = await tracker.claimSeeding(anchorKind: .legacy)
        XCTAssertTrue(seeded)
    }

    // MARK: Finder names, rename in place, identifiers

    func testDisplayNameIsVaultNameAndNeverBareOrPrefixed() {
        for (custom, vault, want) in [(nil, "truenas-vault", "truenas-vault"), (nil, "CryptoMako", "Vault"),
                                      ("CryptoMako - Optimum", "x", "Optimum"), ("", "Home", "Home"),
                                      (nil, "CryptoMako - vault", "vault")] as [(String?, String, String)] {
            let shown = VaultFinderName.effectiveFinderName(custom: custom, vaultName: vault)
            XCTAssertEqual(shown, want)
            XCTAssertFalse(shown.isEmpty)
            XCTAssertNotEqual(shown.lowercased(), "cryptomako")
            XCTAssertFalse(shown.lowercased().hasPrefix("cryptomako - "))
        }
    }

    func testRenameInPlaceKeepsDomainIdentifierAndChangesOnlyDisplayName() {
        var p = VaultProfile(id: "P1", name: "old name", settings: VaultSettings(endpoint: "https://s3.example.invalid", region: "us-east-1", bucket: "b", prefix: "", accessKey: "k"),
                             domainIdentifier: "cryptomako.JTI-1")
        let before = p.domainIdentifier
        let shownBefore = p.effectiveFinderName
        p.name = "new name"
        XCTAssertEqual(p.domainIdentifier, before, "rename never changes the domain identifier")
        XCTAssertNotEqual(p.effectiveFinderName, shownBefore)
        XCTAssertEqual(p.effectiveFinderName, "new name")
        // Re-adding the same identifier with the new display name is the in-place rename.
        let d1 = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(before!), displayName: shownBefore)
        let d2 = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(p.domainIdentifier!), displayName: p.effectiveFinderName)
        XCTAssertEqual(d1.identifier, d2.identifier)
        XCTAssertNotEqual(d1.displayName, d2.displayName)
    }

    func testDomainIdentifierDerivesFromJtiOnly() {
        XCTAssertEqual(AppIdentifiers.domainIdentifier(jti: "ABC"), "cryptomako.ABC")
        XCTAssertEqual(AppIdentifiers.domainIdentifier(jti: "ABC"), AppIdentifiers.domainIdentifier(jti: "ABC"))
        XCTAssertNotEqual(AppIdentifiers.domainIdentifier(jti: "ABC"), AppIdentifiers.domainIdentifier(jti: "ABD"))
    }

    // MARK: Spotlight

    func testSpotlightHiddenNameGetsOneNoIndexSuffix() {
        let shown = VaultFinderName.effectiveFinderName(custom: nil, vaultName: "truenas-vault")
        let hidden = SpotlightHiding.domainDisplayName(finderName: shown, hidden: true)
        XCTAssertEqual(hidden, "truenas-vault.noindex")
        XCTAssertEqual(SpotlightHiding.domainDisplayName(finderName: hidden, hidden: true), "truenas-vault.noindex")
        XCTAssertEqual(SpotlightHiding.domainDisplayName(finderName: shown, hidden: false), "truenas-vault")
        XCTAssertTrue(VaultFinderName.cloudStorageFolderName(hidden).hasSuffix(".noindex"))
    }

    // MARK: import / export

    func testImportExportRoundTripCreatesDistinctProfile() throws {
        let settings = VaultSettings(endpoint: "https://s3.example.invalid:9000", region: "us-east-1", bucket: "b", prefix: "", accessKey: "k")
        let source = VaultProfile(id: "SRC", name: "truenas-vault", settings: settings, domainIdentifier: "cryptomako.JTI-T", usesLegacyStorage: true)
        let payload = VaultExportPayload(profile: source, s3SecretKey: "TEST-SECRET-NOT-REAL", vaultPassword: "dummy")
        let sealed = try VaultExportFile.seal(payload, passphrase: "export-pass-123", iterations: 100_000)
        let opened = try VaultExportFile.open(sealed, passphrase: "export-pass-123")
        let plan = VaultImportPlanner.plan(opened, existing: [source], newID: "IMPORTED")
        XCTAssertNotEqual(plan.profile.id, source.id)
        XCTAssertNil(plan.profile.domainIdentifier, "assigned from the vault jti on first unlock, never copied")
        XCTAssertFalse(plan.profile.usesLegacyStorage)
        XCTAssertNotEqual(plan.profile.stateFiles(directory: nil).passwordAccount, source.stateFiles(directory: nil).passwordAccount)
        XCTAssertNotEqual(VaultFinderName.folderKey(plan.profile.effectiveFinderName), VaultFinderName.folderKey(source.effectiveFinderName))
        XCTAssertEqual(plan.vaultPassword, "dummy")
    }

    func testTwoImportsOfTheSameVaultGetDifferentIdsAndFinderNames() throws {
        let settings = VaultSettings(endpoint: "https://s3.example.invalid:9000", region: "us-east-1", bucket: "b", prefix: "", accessKey: "k")
        let payload = VaultExportPayload(profile: VaultProfile(name: "Shared", settings: settings), s3SecretKey: "s", vaultPassword: "p")
        let a = VaultImportPlanner.plan(payload, existing: [], newID: "A")
        let b = VaultImportPlanner.plan(payload, existing: [a.profile], newID: "B")
        XCTAssertNotEqual(a.profile.id, b.profile.id)
        XCTAssertNotEqual(VaultFinderName.folderKey(a.profile.effectiveFinderName), VaultFinderName.folderKey(b.profile.effectiveFinderName))
    }
}
