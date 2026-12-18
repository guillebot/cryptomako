import CryptoMakoS3
import CryptoMakoShared
@testable import CryptoMakoFileProvider
@testable import CryptoMakoVault
import FileProvider
import UniformTypeIdentifiers
import XCTest

/// Drives the real FileProviderExtension callbacks (item, enumerate, fetch, create,
/// modify, delete) against an in-memory vault. Only the lock state and the unlock
/// are injected (VaultIndex.Backend); the lock gate itself is production code.
final class FileProviderExtensionTests: XCTestCase {
    private let password = "correct horse battery"
    private var store: InMemoryStore!
    private var lockState = LockBox()
    private var ext: FileProviderExtension!
    private var unlocks = Counter()
    private var tmp: URL!

    override func setUp() async throws {
        try await super.setUp()
        tmp = FileManager.default.temporaryDirectory.appendingPathComponent("fpext-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        store = InMemoryStore(objects: [:])
        let loc = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: "", accessKey: "k")
        _ = try await VaultCreator.create(store: store, location: loc, passphrase: password)
        lockState = LockBox()
        lockState.state = .unlockedNow()
        unlocks = Counter()
        let backend = VaultIndex.Backend(
            lockState: { [lockState] in lockState.state },
            unlock: { [store, password, unlocks] in
                unlocks.increment()
                return try await VaultSession.unlock(location: loc, passphrase: password, store: store!)
            }
        )
        let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier("cryptomako.test"), displayName: "Test")
        ext = FileProviderExtension(
            domain: domain,
            index: VaultIndex(domainIdentifier: "cryptomako.test", backend: backend),
            remoteChangesURL: tmp.appendingPathComponent("remote-changes.json")
        )
    }

    override func tearDown() async throws {
        ext.invalidate()
        try? FileManager.default.removeItem(at: tmp)
        try await super.tearDown()
    }

    // MARK: helpers

    private var request: NSFileProviderRequest { NSFileProviderRequest() }

    private func file(_ text: String) throws -> URL {
        let u = tmp.appendingPathComponent(UUID().uuidString)
        try Data(text.utf8).write(to: u)
        return u
    }

    private func create(_ name: String, parent: NSFileProviderItemIdentifier = .rootContainer, folder: Bool = false, contents: URL? = nil) async throws -> NSFileProviderItem {
        let template = TemplateItem(id: NSFileProviderItemIdentifier(UUID().uuidString), parent: parent, filename: name, type: folder ? .folder : .data)
        return try await withCheckedThrowingContinuation { cont in
            _ = ext.createItem(basedOn: template, fields: [.filename, .contents], contents: contents, options: [], request: request) { item, _, _, error in
                if let item { cont.resume(returning: item) } else { cont.resume(throwing: error ?? NSFileProviderError(.noSuchItem)) }
            }
        }
    }

    private func item(_ id: NSFileProviderItemIdentifier) async throws -> NSFileProviderItem {
        try await withCheckedThrowingContinuation { cont in
            _ = ext.item(for: id, request: request) { item, error in
                if let item { cont.resume(returning: item) } else { cont.resume(throwing: error ?? NSFileProviderError(.noSuchItem)) }
            }
        }
    }

    private func fetch(_ id: NSFileProviderItemIdentifier) async throws -> (URL, NSFileProviderItem) {
        try await withCheckedThrowingContinuation { cont in
            _ = ext.fetchContents(for: id, version: nil, request: request) { url, item, error in
                if let url, let item { cont.resume(returning: (url, item)) } else { cont.resume(throwing: error ?? NSFileProviderError(.noSuchItem)) }
            }
        }
    }

    private func modify(_ template: NSFileProviderItem, fields: NSFileProviderItemFields, contents: URL? = nil, base: String = "0") async throws -> (NSFileProviderItem, Bool) {
        let version = NSFileProviderItemVersion(contentVersion: Data(base.utf8), metadataVersion: Data("m".utf8))
        return try await withCheckedThrowingContinuation { cont in
            _ = ext.modifyItem(template, baseVersion: version, changedFields: fields, contents: contents, options: [], request: request) { item, _, pending, error in
                if let item { cont.resume(returning: (item, pending)) } else { cont.resume(throwing: error ?? NSFileProviderError(.noSuchItem)) }
            }
        }
    }

    private func delete(_ id: NSFileProviderItemIdentifier) async throws {
        let version = NSFileProviderItemVersion(contentVersion: Data("0".utf8), metadataVersion: Data())
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            _ = ext.deleteItem(identifier: id, baseVersion: version, options: [.recursive], request: request) { error in
                if let error { cont.resume(throwing: error) } else { cont.resume() }
            }
        }
    }

    private func enumerate(_ container: NSFileProviderItemIdentifier) async throws -> [NSFileProviderItem] {
        let enumerator = try ext.enumerator(for: container, request: request)
        let collector = Collector()
        enumerator.enumerateItems(for: collector, startingAt: NSFileProviderPage.initialPageSortedByName as NSFileProviderPage)
        await fulfillment(of: [collector.done], timeout: 20)
        enumerator.invalidate()
        if let error = collector.error { throw error }
        return collector.items
    }

    private func names(_ container: NSFileProviderItemIdentifier = .rootContainer) async throws -> [String] {
        try await enumerate(container).map(\.filename).sorted()
    }

    private func assertNotAuthenticated(_ error: Error, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertEqual((error as NSError).domain, NSFileProviderErrorDomain, file: file, line: line)
        XCTAssertEqual((error as NSError).code, NSFileProviderError.Code.notAuthenticated.rawValue, file: file, line: line)
    }

    // MARK: lock gate

    func testLockedVaultRefusesEnumerationAndWrites() async throws {
        lockState.state = .lockedNow()
        let before = store.objects.count
        do { _ = try await names(); XCTFail("enumerate while locked") } catch { assertNotAuthenticated(error) }
        do { _ = try await create("x.txt", contents: try file("x")); XCTFail("create while locked") } catch { assertNotAuthenticated(error) }
        do { _ = try await create("Folder", folder: true); XCTFail("mkdir while locked") } catch { assertNotAuthenticated(error) }
        XCTAssertEqual(store.objects.count, before, "nothing may reach the bucket while locked")
        XCTAssertEqual(unlocks.value, 0, "the extension must not unlock while the app is locked")
    }

    func testMissingLockStateIsTreatedAsLocked() async throws {
        lockState.state = nil
        do { _ = try await names(); XCTFail("enumerate without a lock file") } catch { assertNotAuthenticated(error) }
        lockState.state = VaultLockState(locked: false, token: "")
        do { _ = try await names(); XCTFail("an empty token is not an unlock") } catch { assertNotAuthenticated(error) }
        XCTAssertEqual(unlocks.value, 0)
    }

    func testSessionIsReusedUntilTheTokenChanges() async throws {
        _ = try await names()
        _ = try await names()
        XCTAssertEqual(unlocks.value, 1)
        lockState.state = .unlockedNow()
        _ = try await names()
        XCTAssertEqual(unlocks.value, 2, "a new unlock token must drop the cached session")
        lockState.state = .lockedNow()
        do { _ = try await names(); XCTFail("locked again") } catch { assertNotAuthenticated(error) }
        lockState.state = .unlockedNow()
        _ = try await names()
        XCTAssertEqual(unlocks.value, 3)
    }

    // MARK: reads

    func testSystemContainersAndRoot() async throws {
        let v1 = try await item(.trashContainer)
        XCTAssertEqual(v1.itemIdentifier, .trashContainer)
        let v2 = try await item(.workingSet)
        XCTAssertEqual(v2.itemIdentifier, .workingSet)
        let root = try await item(.rootContainer)
        XCTAssertEqual(root.itemIdentifier, .rootContainer)
        let v3 = try await enumerate(.trashContainer)
        XCTAssertTrue(v3.isEmpty)
        do { _ = try await item(NSFileProviderItemIdentifier("garbage")); XCTFail("unknown id") } catch {
            XCTAssertEqual((error as NSError).code, NSFileProviderError.Code.noSuchItem.rawValue)
        }
        XCTAssertThrowsError(try ext.enumerator(for: NSFileProviderItemIdentifier("garbage"), request: request))
    }

    // MARK: create / read / modify / delete

    func testCreateEnumerateFetchRoundTrip() async throws {
        let folder = try await create("Photos", folder: true)
        XCTAssertEqual(folder.filename, "Photos")
        let f = try await create("hello.txt", contents: try file("hello vault"))
        let v4 = try await names()
        XCTAssertEqual(v4, ["hello.txt", "Photos"].sorted())

        let inner = try await create("inner.txt", parent: folder.itemIdentifier, contents: try file("nested"))
        let v5 = try await names(folder.itemIdentifier)
        XCTAssertEqual(v5, ["inner.txt"])
        let v6 = try await item(inner.itemIdentifier)
        XCTAssertEqual(v6.parentItemIdentifier, folder.itemIdentifier)
        let v7 = try await item(folder.itemIdentifier)
        XCTAssertEqual(v7.filename, "Photos")

        let (url, fetched) = try await fetch(f.itemIdentifier)
        defer { try? FileManager.default.removeItem(at: url) }
        XCTAssertEqual(try String(contentsOf: url, encoding: .utf8), "hello vault")
        XCTAssertEqual(fetched.documentSize??.intValue, 11)

        // Nothing in the bucket is cleartext.
        for (key, data) in store.objects {
            XCTAssertFalse(key.contains("hello") || key.contains("Photos"), key)
            XCTAssertNil(String(data: data, encoding: .utf8).flatMap { $0.contains("hello vault") ? $0 : nil })
        }
    }

    func testEmptyFileCreate() async throws {
        let f = try await create("empty.txt")
        let (url, _) = try await fetch(f.itemIdentifier)
        defer { try? FileManager.default.removeItem(at: url) }
        XCTAssertEqual(try Data(contentsOf: url).count, 0)
    }

    func testCreatingAnExistingFolderLinksToIt() async throws {
        let a = try await create("Docs", folder: true)
        let b = try await create("Docs", folder: true)
        XCTAssertEqual(a.itemIdentifier, b.itemIdentifier)
        let v8 = try await names()
        XCTAssertEqual(v8, ["Docs"])
    }

    func testCreatingATakenFileNameKeepsTheServerCopy() async throws {
        _ = try await create("a.txt", contents: try file("server"))
        let same = try await create("a.txt", contents: try file("server"))
        XCTAssertEqual(same.filename, "a.txt", "same content links to the existing file")
        let other = try await create("a.txt", contents: try file("mine"))
        XCTAssertNotEqual(other.filename, "a.txt", "different content becomes a conflict copy")
        let v9 = try await names()
        XCTAssertEqual(v9.count, 2)
    }

    func testRenameMoveAndEditContents() async throws {
        let folder = try await create("Box", folder: true)
        let f = try await create("old.txt", contents: try file("v1"))
        let renamed = try await modify(TemplateItem(id: f.itemIdentifier, parent: .rootContainer, filename: "new.txt", type: .data), fields: [.filename])
        XCTAssertEqual(renamed.0.filename, "new.txt")
        let v10 = try await names()
        XCTAssertEqual(v10, ["Box", "new.txt"])

        let moved = try await modify(TemplateItem(id: renamed.0.itemIdentifier, parent: folder.itemIdentifier, filename: "new.txt", type: .data), fields: [.parentItemIdentifier])
        let v11 = try await names(folder.itemIdentifier)
        XCTAssertEqual(v11, ["new.txt"])

        let base = try XCTUnwrap(moved.0.itemVersion?.contentVersion).flatMap { String(data: $0, encoding: .utf8) } ?? ""
        let edited = try await modify(TemplateItem(id: moved.0.itemIdentifier, parent: folder.itemIdentifier, filename: "new.txt", type: .data), fields: [.contents], contents: try file("version two"), base: base)
        let (url, _) = try await fetch(edited.0.itemIdentifier)
        defer { try? FileManager.default.removeItem(at: url) }
        XCTAssertEqual(try String(contentsOf: url, encoding: .utf8), "version two")
    }

    /// Security review M4: an edit with no known server version ("0") must not
    /// overwrite the existing file; the server copy stays and ours becomes a conflict copy.
    func testEditWithVersionZeroKeepsTheServerCopy() async throws {
        let f = try await create("shared.txt", contents: try file("server"))
        let result = try await modify(TemplateItem(id: f.itemIdentifier, parent: .rootContainer, filename: "shared.txt", type: .data), fields: [.contents], contents: try file("blind edit"), base: "0")
        XCTAssertTrue(result.1, "conflict reported as pending re-fetch")
        let (url, _) = try await fetch(f.itemIdentifier)
        defer { try? FileManager.default.removeItem(at: url) }
        XCTAssertEqual(try String(contentsOf: url, encoding: .utf8), "server")
        let all = try await names()
        XCTAssertEqual(all.count, 2, "ours saved beside the server copy: \(all)")
    }

    func testRenameOntoATakenNameIsACollision() async throws {
        _ = try await create("a.txt", contents: try file("a"))
        let b = try await create("b.txt", contents: try file("b"))
        do {
            _ = try await modify(TemplateItem(id: b.itemIdentifier, parent: .rootContainer, filename: "a.txt", type: .data), fields: [.filename])
            XCTFail("rename onto a taken name")
        } catch {
            XCTAssertEqual((error as NSError).code, NSFileProviderError.Code.filenameCollision.rawValue)
        }
    }

    func testTrashMovesIntoTheVaultTrashInsteadOfDeleting() async throws {
        let f = try await create("bin-me.txt", contents: try file("keep"))
        _ = try await modify(TemplateItem(id: f.itemIdentifier, parent: .trashContainer, filename: "bin-me.txt", type: .data), fields: [.parentItemIdentifier])
        let root = try await names()
        XCTAssertFalse(root.contains("bin-me.txt"))
        XCTAssertEqual(root.count, 1, "the vault trash folder appears instead")
    }

    func testDeleteFileAndFolderRecursively() async throws {
        let folder = try await create("Old", folder: true)
        _ = try await create("x.txt", parent: folder.itemIdentifier, contents: try file("x"))
        let f = try await create("y.txt", contents: try file("y"))
        try await delete(f.itemIdentifier)
        try await delete(folder.itemIdentifier)
        let v12 = try await names()
        XCTAssertTrue(v12.isEmpty)
        do { _ = try await item(f.itemIdentifier); XCTFail("deleted file still resolves") } catch {}
    }

    func testFetchOfAMissingFileFails() async throws {
        let f = try await create("gone.txt", contents: try file("x"))
        for key in store.objects.keys where key.hasSuffix(".c9r") && !key.hasSuffix("dirid.c9r") && key.hasPrefix("d/") {
            store.objects.removeValue(forKey: key)
        }
        do { _ = try await fetch(f.itemIdentifier); XCTFail("fetch of a removed object") } catch {}
    }
}

// MARK: - Test doubles

final class TemplateItem: NSObject, NSFileProviderItem {
    let itemIdentifier: NSFileProviderItemIdentifier
    let parentItemIdentifier: NSFileProviderItemIdentifier
    let filename: String
    let contentType: UTType

    init(id: NSFileProviderItemIdentifier, parent: NSFileProviderItemIdentifier, filename: String, type: UTType) {
        itemIdentifier = id
        parentItemIdentifier = parent
        self.filename = filename
        contentType = type
    }
}

final class Collector: NSObject, NSFileProviderEnumerationObserver, @unchecked Sendable {
    var items: [NSFileProviderItem] = []
    var error: Error?
    let done = XCTestExpectation(description: "enumeration finished")
    func didEnumerate(_ updatedItems: [NSFileProviderItem]) { items += updatedItems }
    func finishEnumerating(upTo nextPage: NSFileProviderPage?) { done.fulfill() }
    func finishEnumeratingWithError(_ error: Error) { self.error = error; done.fulfill() }
}

final class LockBox: @unchecked Sendable {
    private let lock = NSLock()
    private var _state: VaultLockState?
    var state: VaultLockState? {
        get { lock.withLock { _state } }
        set { lock.withLock { _state = newValue } }
    }
}

final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var _value = 0
    var value: Int { lock.withLock { _value } }
    func increment() { lock.withLock { _value += 1 } }
}
