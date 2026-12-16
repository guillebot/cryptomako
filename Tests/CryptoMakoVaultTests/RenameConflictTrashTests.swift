import CryptoMakoS3
import CryptoMakoShared
@testable import CryptoMakoVault
import Foundation
import XCTest

/// 1.2.8: rename/move, conflict copies, trash, padded .c9s, dirid.c9r.
final class RenameConflictTrashTests: XCTestCase {
    private var root: URL!
    private let pass = "rename-conflict-test"
    private let fm = FileManager.default

    override func setUpWithError() throws {
        root = fm.temporaryDirectory.appendingPathComponent("cm-128-\(UUID().uuidString)")
        try VaultFixture.create(at: root, passphrase: pass)
    }

    override func tearDownWithError() throws { try? fm.removeItem(at: root) }

    private func unlock() async throws -> VaultSession {
        let location = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "b", prefix: "", accessKey: "k")
        return try await VaultSession.unlock(location: location, passphrase: pass, store: DirectoryObjectStore(root: root))
    }

    private func node(_ s: VaultSession, _ name: String, in dirId: String = "") async throws -> VaultNode {
        let all = try await s.list(dirId: dirId)
        return try XCTUnwrap(all.first { $0.cleartextName == name }, "\(name) not listed")
    }

    private func exists(_ key: String) -> Bool { fm.fileExists(atPath: root.appendingPathComponent(key).path) }

    private func temp(_ text: String) throws -> URL {
        let url = fm.temporaryDirectory.appendingPathComponent("cm-128-src-\(UUID().uuidString)")
        try Data(text.utf8).write(to: url)
        addTeardownBlock { try? FileManager.default.removeItem(at: url) }
        return url
    }

    // MARK: Rename / move

    func testRenameFileKeepsContentAndRemovesOldObject() async throws {
        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        let moved = try await s.rename(hello, toParentDirId: "", newName: "greeting.txt")
        XCTAssertFalse(exists(hello.ciphertextKey))
        XCTAssertTrue(exists(moved.ciphertextKey))
        let data = try await s.cat(cleartextPath: "/greeting.txt")
        XCTAssertEqual(data, VaultFixture.helloContents)
        let names = try await s.list(dirId: "").map(\.cleartextName)
        XCTAssertFalse(names.contains("hello.txt"))
    }

    func testMoveFileIntoFolder() async throws {
        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        let notes = try await node(s, "notes")
        let moved = try await s.rename(hello, toParentDirId: try XCTUnwrap(notes.dirId), newName: "hello.txt")
        XCTAssertEqual(moved.parentDirId, notes.dirId)
        let data = try await s.cat(cleartextPath: "/notes/hello.txt")
        XCTAssertEqual(data, VaultFixture.helloContents)
        XCTAssertFalse(exists(hello.ciphertextKey))
    }

    func testRenameFolderMovesOnlyDirC9r() async throws {
        let s = try await unlock()
        let notes = try await node(s, "notes")
        let todo = try await node(s, "todo.md", in: try XCTUnwrap(notes.dirId))
        let bin = try await node(s, "bin")
        let moved = try await s.rename(notes, toParentDirId: try XCTUnwrap(bin.dirId), newName: "archive")
        XCTAssertEqual(moved.dirId, notes.dirId)
        XCTAssertTrue(exists(todo.ciphertextKey), "folder contents are never rewritten")
        XCTAssertFalse(exists(notes.ciphertextKey))
        let data = try await s.cat(cleartextPath: "/bin/archive/todo.md")
        XCTAssertEqual(data, VaultFixture.todoContents)
    }

    func testRenameRefusesExistingNameUnlessReplacing() async throws {
        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        do {
            _ = try await s.rename(hello, toParentDirId: "", newName: VaultFixture.cafeName)
            XCTFail("must refuse")
        } catch VaultError.alreadyExists {}
        let cafe = try await node(s, VaultFixture.cafeName)
        let moved = try await s.rename(hello, toParentDirId: "", newName: VaultFixture.cafeName, replaceExisting: true)
        XCTAssertEqual(moved.ciphertextKey, cafe.ciphertextKey, "replaces at the stored key")
        let data = try await s.cat(cleartextPath: "/" + VaultFixture.cafeName)
        XCTAssertEqual(data, VaultFixture.helloContents)
    }

    func testFolderCannotMoveIntoItself() async throws {
        let s = try await unlock()
        let notes = try await node(s, "notes")
        do {
            _ = try await s.rename(notes, toParentDirId: try XCTUnwrap(notes.dirId), newName: "x")
            XCTFail("must refuse")
        } catch VaultError.invalidPath {}
    }

    // MARK: Long names (.c9s)

    func testLongNamesAreWrittenPadded() async throws {
        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        let longName = String(repeating: "x", count: 200) + ".txt"
        let moved = try await s.rename(hello, toParentDirId: "", newName: longName)
        XCTAssertTrue(moved.cipherName.hasSuffix("=.c9s"), moved.cipherName)
        XCTAssertTrue(exists(moved.ciphertextKey))
        let data = try await s.cat(cleartextPath: "/" + longName)
        XCTAssertEqual(data, VaultFixture.helloContents)
        let back = try await s.rename(moved, toParentDirId: "", newName: "short.txt")
        XCTAssertFalse(exists(moved.ciphertextKey))
        XCTAssertFalse(exists(String(moved.ciphertextKey.dropLast("contents.c9r".count)) + "name.c9s"))
        XCTAssertTrue(exists(back.ciphertextKey))
    }

    func testRenamingAnUnpaddedC9sEntryRewritesItPadded() async throws {
        let s0 = try await unlock()
        let long = try await node(s0, VaultFixture.longName)
        let folder = String(long.ciphertextKey.dropLast("contents.c9r".count))
        let hash = String(long.cipherName.dropLast(4))
        let unpadded = CipherNamePadding.unpadded(hash)
        XCTAssertNotEqual(unpadded, hash, "SHA-1 base64 always needs one '='")
        let parent = String(folder.dropLast(long.cipherName.count + 1))
        try fm.moveItem(at: root.appendingPathComponent(folder), to: root.appendingPathComponent(parent + unpadded + ".c9s/"))

        let s = try await unlock()
        let old = try await node(s, VaultFixture.longName)
        XCTAssertEqual(old.cipherName, unpadded + ".c9s")
        let renamed = try await s.rename(old, toParentDirId: "", newName: VaultFixture.longName + "2")
        XCTAssertTrue(renamed.cipherName.hasSuffix("=.c9s"))
        XCTAssertFalse(exists(parent + unpadded + ".c9s/contents.c9r"))
        XCTAssertFalse(exists(parent + unpadded + ".c9s/name.c9s"))
        let data = try await s.cat(cleartextPath: "/" + VaultFixture.longName + "2")
        XCTAssertEqual(data, VaultFixture.longContents)
    }

    func testOverwriteInAnUnpaddedC9sFolderUsesTheStoredKey() async throws {
        let s0 = try await unlock()
        let long = try await node(s0, VaultFixture.longName)
        let folder = String(long.ciphertextKey.dropLast("contents.c9r".count))
        let hash = String(long.cipherName.dropLast(4))
        let other = hash.hasSuffix("=") ? CipherNamePadding.unpadded(hash) : CipherNamePadding.padded(hash)
        let parent = String(folder.dropLast(long.cipherName.count + 1))
        let moved = parent + other + ".c9s/"
        try fm.moveItem(at: root.appendingPathComponent(folder), to: root.appendingPathComponent(moved))

        let s = try await unlock()
        let stored = try await node(s, VaultFixture.longName)
        XCTAssertEqual(stored.ciphertextKey, moved + "contents.c9r")
        let written = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: VaultFixture.longName, contentsURL: try temp("v2"), existing: stored)
        XCTAssertEqual(written.ciphertextKey, stored.ciphertextKey)
        XCTAssertFalse(exists(folder + "contents.c9r"), "no second .c9s folder")
        let data = try await s.cat(cleartextPath: "/" + VaultFixture.longName)
        XCTAssertEqual(data, Data("v2".utf8))
    }

    func testOverwriteOfAnUnpaddedFileUsesTheStoredKey() async throws {
        let s0 = try await unlock()
        let hello = try await node(s0, "hello.txt")
        let twin = try XCTUnwrap(CipherNamePadding.twinKey(hello.ciphertextKey))
        try fm.moveItem(at: root.appendingPathComponent(hello.ciphertextKey), to: root.appendingPathComponent(twin))
        let s = try await unlock()
        let stored = try await node(s, "hello.txt")
        let written = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "hello.txt", contentsURL: try temp("v2"), existing: stored)
        XCTAssertEqual(written.ciphertextKey, twin)
        XCTAssertFalse(exists(hello.ciphertextKey), "no padded copy")
    }

    // MARK: Twins (shadows)

    func testDeletingAFolderRemovesItsOtherSpelling() async throws {
        let s0 = try await unlock()
        // Find a folder name whose encrypted name carries base64 padding.
        var made: VaultNode?
        for i in 0..<12 {
            let dir = try await s0.createDirectory(parentDirId: "", cleartextName: "padded-\(i)")
            if dir.cipherName.contains("=") { made = dir; break }
        }
        let notes = try XCTUnwrap(made, "no padded folder name in 12 tries")
        let folder = String(notes.ciphertextKey.dropLast("dir.c9r".count))
        let bare = String(notes.cipherName.dropLast(4))
        let other = CipherNamePadding.unpadded(bare)
        let parent = String(folder.dropLast(notes.cipherName.count + 1))
        let twinFolder = parent + other + ".c9r/"
        try fm.createDirectory(at: root.appendingPathComponent(twinFolder), withIntermediateDirectories: true)
        try fm.copyItem(at: root.appendingPathComponent(notes.ciphertextKey), to: root.appendingPathComponent(twinFolder + "dir.c9r"))

        let s = try await unlock()
        let listed = try await s.list(dirId: "").filter { $0.cleartextName == notes.cleartextName }
        XCTAssertEqual(listed.count, 1)
        try await s.deleteDirectory(node: listed[0], recursive: true)
        XCTAssertFalse(exists(notes.ciphertextKey))
        XCTAssertFalse(exists(twinFolder + "dir.c9r"))
    }

    func testDeletingALongNameRemovesItsOtherSpelling() async throws {
        let s0 = try await unlock()
        let long = try await node(s0, VaultFixture.longName)
        let folder = String(long.ciphertextKey.dropLast("contents.c9r".count))
        let hash = String(long.cipherName.dropLast(4))
        let other = hash.hasSuffix("=") ? CipherNamePadding.unpadded(hash) : CipherNamePadding.padded(hash)
        let parent = String(folder.dropLast(long.cipherName.count + 1))
        let twin = parent + other + ".c9s/"
        try fm.copyItem(at: root.appendingPathComponent(folder), to: root.appendingPathComponent(twin))

        let s = try await unlock()
        let listed = try await s.list(dirId: "").filter { $0.cleartextName == VaultFixture.longName }
        XCTAssertEqual(listed.count, 1)
        try await s.deleteFile(node: listed[0])
        XCTAssertFalse(exists(folder + "contents.c9r"))
        XCTAssertFalse(exists(twin + "contents.c9r"))
        XCTAssertFalse(exists(twin + "name.c9s"))
    }

    // MARK: Conflicts

    func testChangedOnServerIsAConflictAndOursBecomesAConflictCopy() async throws {
        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        let baseTag = try XCTUnwrap(hello.eTag)
        // The other device writes first.
        try await Task.sleep(nanoseconds: 5_000_000)
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "hello.txt", contentsURL: try temp("theirs"), existing: hello)
        let ours = try temp("ours")
        do {
            _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "hello.txt", contentsURL: ours, existing: hello, condition: .ifMatch(baseTag))
            XCTFail("must be a conflict")
        } catch VaultError.conflict {}
        let date = ISO8601DateFormatter().date(from: "2026-12-15T23:30:00Z")!
        let copy = try await s.saveConflictCopy(parentDirId: "", originalName: "hello.txt", contentsURL: ours, device: "Studio/Mac:1", date: date)
        let expected = ConflictName.make("hello.txt", device: "Studio/Mac:1", date: date)
        XCTAssertEqual(copy.cleartextName, expected)
        let theirs = try await s.cat(cleartextPath: "/hello.txt")
        XCTAssertEqual(theirs, Data("theirs".utf8), "the server copy is kept")
        let saved = try await s.cat(cleartextPath: "/" + expected)
        XCTAssertEqual(saved, Data("ours".utf8))
        // A second conflict in the same minute gets a number.
        let again = try await s.saveConflictCopy(parentDirId: "", originalName: "hello.txt", contentsURL: ours, device: "Studio/Mac:1", date: date)
        XCTAssertEqual(again.cleartextName, ConflictName.make("hello.txt", device: "Studio/Mac:1", date: date, counter: 2))
    }

    func testUnchangedFileUploadsWithIfMatch() async throws {
        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        let written = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "hello.txt", contentsURL: try temp("v2"), existing: hello, condition: .ifMatch(try XCTUnwrap(hello.eTag)))
        XCTAssertNotNil(written.eTag)
        XCTAssertNotEqual(written.eTag, hello.eTag)
    }

    func testNewFileThatAppearedOnTheServerIsAConflict() async throws {
        let s = try await unlock()
        do {
            _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "hello.txt", contentsURL: try temp("mine"), condition: .ifNoneMatch)
            XCTFail("must be a conflict")
        } catch VaultError.conflict {}
        let fresh = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "fresh.txt", contentsURL: try temp("mine"), condition: .ifNoneMatch)
        XCTAssertEqual(fresh.cleartextName, "fresh.txt")
    }

    func testHeadFallbackDetectsConflicts() async throws {
        // Stores without conditional uploads use the protocol default (HEAD check).
        let store = HeadOnlyStore(DirectoryObjectStore(root: root))
        let key = "probe.c9r"
        try await store.putObject(key: key, data: Data("a".utf8))
        let tag = try await store.headObject(key: key).eTag
        let src = try temp("b")
        do {
            _ = try await store.putObject(key: key, from: src, condition: .ifNoneMatch)
            XCTFail("exists")
        } catch ObjectStoreError.preconditionFailed {}
        do {
            _ = try await store.putObject(key: key, from: src, condition: .ifMatch("stale"))
            XCTFail("stale")
        } catch ObjectStoreError.preconditionFailed {}
        _ = try await store.putObject(key: key, from: src, condition: .ifMatch(try XCTUnwrap(tag)))
    }

    func testConflictNameFormat() {
        var utc = Calendar(identifier: .gregorian)
        utc.timeZone = TimeZone(identifier: "America/Argentina/Buenos_Aires")!
        let date = ISO8601DateFormatter().date(from: "2026-12-15T23:30:00Z")!
        let tz = TimeZone(identifier: "America/Argentina/Buenos_Aires")!
        XCTAssertEqual(ConflictName.make("report.pdf", device: "Guille's Mac/Studio: 2", date: date, timeZone: tz),
                       "report (Conflict from Guille's MacStudio 2 2026-12-15 2030).pdf")
        XCTAssertEqual(ConflictName.make("archive.tar.gz", device: "mb", date: date, timeZone: tz),
                       "archive.tar (Conflict from mb 2026-12-15 2030).gz")
        XCTAssertEqual(ConflictName.make(".bashrc", device: "mb", date: date, timeZone: tz),
                       ".bashrc (Conflict from mb 2026-12-15 2030)")
        XCTAssertEqual(ConflictName.make("README", device: "mb", date: date, timeZone: tz, counter: 3),
                       "README (Conflict from mb 2026-12-15 2030 3)")
        XCTAssertEqual(ConflictName.numbered("a.txt", 2), "a 2.txt")
    }

    // MARK: Trash

    func testMoveToTrashKeepsTheFileInTheVault() async throws {
        let s = try await unlock()
        let hello = try await node(s, "hello.txt")
        let trashed = try await s.moveToVaultTrash(hello)
        let trash = try await node(s, VaultSession.trashFolderName)
        XCTAssertEqual(trashed.parentDirId, trash.dirId)
        let data = try await s.cat(cleartextPath: "/\(VaultSession.trashFolderName)/hello.txt")
        XCTAssertEqual(data, VaultFixture.helloContents)
        // Same name again → "hello 2.txt"; trashing from the trash changes nothing.
        let again = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "hello.txt", contentsURL: try temp("x"))
        let second = try await s.moveToVaultTrash(again)
        XCTAssertEqual(second.cleartextName, "hello 2.txt")
        let same = try await s.moveToVaultTrash(second)
        XCTAssertEqual(same.ciphertextKey, second.ciphertextKey)
    }

    // MARK: dirid.c9r

    func testNewFoldersWriteAnEncryptedDirIdBackup() async throws {
        let s = try await unlock()
        let made = try await s.createDirectory(parentDirId: "", cleartextName: "fresh")
        let id = try XCTUnwrap(made.dirId)
        let prefix = try s.withCryptor { try DirLayout.ciphertextDirectoryPrefix(prefix: "", cryptor: s.cryptor, dirId: id) }
        let backup = try Data(contentsOf: root.appendingPathComponent(prefix + "dirid.c9r"))
        XCTAssertEqual(backup.count, 68 + 12 + id.utf8.count + 16, "header + one chunk, like Cryptomator")
        XCTAssertNotEqual(backup, Data(id.utf8))
        XCTAssertEqual(s.readDirIdBackup(backup), id)
        let marker = try Data(contentsOf: root.appendingPathComponent(made.ciphertextKey))
        XCTAssertEqual(marker, Data(id.utf8), "dir.c9r stays plain text")
    }

    func testDirIdBackupReaderAcceptsAllForms() async throws {
        let s = try await unlock()
        XCTAssertEqual(s.readDirIdBackup(Data()), "")
        XCTAssertEqual(s.readDirIdBackup(Data("0D7163D6-EDB7-4B3B-BE69-1F4996DDB3BC".utf8)), "0D7163D6-EDB7-4B3B-BE69-1F4996DDB3BC")
        XCTAssertEqual(s.readDirIdBackup(try s.encryptSmall(Data())), "")
        XCTAssertNil(s.readDirIdBackup(Data(repeating: 7, count: 100)))
    }
}

/// An ObjectStore that only has the protocol's default conditional upload (HEAD check).
private struct HeadOnlyStore: ObjectStore {
    let inner: DirectoryObjectStore
    init(_ inner: DirectoryObjectStore) { self.inner = inner }
    func getObject(key: String) async throws -> Data { try await inner.getObject(key: key) }
    func getObject(key: String, to fileURL: URL) async throws { try await inner.getObject(key: key, to: fileURL) }
    func headObject(key: String) async throws -> ListedObject { try await inner.headObject(key: key) }
    func listImmediate(prefix: String) async throws -> PrefixListing { try await inner.listImmediate(prefix: prefix) }
    func putObject(key: String, data: Data) async throws { try await inner.putObject(key: key, data: data) }
    func deleteObject(key: String) async throws { try await inner.deleteObject(key: key) }
}
