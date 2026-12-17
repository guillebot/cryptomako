import CryptoMakoShared
@testable import CryptoMakoS3
@testable import CryptoMakoVault
import XCTest

/// Fixes from the 2026-12 production review: fail-closed S3 responses and listings,
/// share-string endpoint checks, write/delete ordering and recursive-delete guards.
final class ProdReviewFixTests: XCTestCase {
    private let password = "correct horse battery"

    private func openVault(_ store: ObjectStore) async throws -> VaultSession {
        let loc = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: "", accessKey: "k")
        _ = try await VaultCreator.create(store: store, location: loc, passphrase: password)
        return try await VaultSession.unlock(location: loc, passphrase: password, store: store)
    }

    private func tempFile(_ text: String) throws -> URL {
        let u = FileManager.default.temporaryDirectory.appendingPathComponent("prt-\(UUID().uuidString)")
        try Data(text.utf8).write(to: u)
        return u
    }

    // MARK: S3 listing pagination

    private func page(truncated: Bool, token: String?) -> ListObjectsParser.Result {
        ListObjectsParser.Result(listing: PrefixListing(objects: [], commonPrefixes: []), nextContinuationToken: token, isTruncated: truncated)
    }

    func testListTokenStopsWhenNotTruncated() throws {
        var seen = Set<String>()
        XCTAssertNil(try S3ObjectStore.nextListToken(page(truncated: false, token: "t"), prefix: "p/", seen: &seen))
    }

    func testListTokenAdvancesOnce() throws {
        var seen = Set<String>()
        XCTAssertEqual(try S3ObjectStore.nextListToken(page(truncated: true, token: "a"), prefix: "p/", seen: &seen), "a")
        XCTAssertEqual(try S3ObjectStore.nextListToken(page(truncated: true, token: "b"), prefix: "p/", seen: &seen), "b")
        XCTAssertThrowsError(try S3ObjectStore.nextListToken(page(truncated: true, token: "a"), prefix: "p/", seen: &seen))
    }

    func testTruncatedListingWithoutTokenFailsClosed() {
        var seen = Set<String>()
        XCTAssertThrowsError(try S3ObjectStore.nextListToken(page(truncated: true, token: nil), prefix: "p/", seen: &seen))
        XCTAssertThrowsError(try S3ObjectStore.nextListToken(page(truncated: true, token: ""), prefix: "p/", seen: &seen))
    }

    private func mockStore(_ protocolClass: AnyClass = MockURLProtocol.self) throws -> S3ObjectStore {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [protocolClass]
        return try S3ObjectStore(
            settings: S3Settings(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "b", accessKey: "a", secretKey: "s"),
            session: URLSession(configuration: config)
        )
    }

    func testServerRepeatingContinuationTokenDoesNotLoopForever() async throws {
        let store = try mockStore()
        defer { MockURLProtocol.handler = nil }
        let xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <ListBucketResult><IsTruncated>true</IsTruncated><NextContinuationToken>same</NextContinuationToken>
        <Contents><Key>p/a</Key><Size>1</Size><ETag>"e"</ETag></Contents></ListBucketResult>
        """
        MockURLProtocol.handler = { request in
            (HTTPURLResponse(url: request.url!, statusCode: 200, httpVersion: nil, headerFields: nil)!, Data(xml.utf8))
        }
        do {
            _ = try await store.listImmediate(prefix: "p/")
            XCTFail("a repeated continuation token must fail the listing")
        } catch ObjectStoreError.transport(let message) {
            XCTAssertTrue(message.contains("repeated"), message)
        }
    }

    func testNonHTTPResponseFailsClosed() async throws {
        let store = try mockStore(NonHTTPURLProtocol.self)
        do {
            _ = try await store.getObject(key: "k")
            XCTFail("a non-HTTP response must not count as success")
        } catch ObjectStoreError.transport(let message) {
            XCTAssertTrue(message.contains("non-HTTP"), message)
        }
        do {
            try await store.deleteObject(key: "k")
            XCTFail("a non-HTTP response must not count as a delete")
        } catch ObjectStoreError.transport {}
    }

    // MARK: Share string endpoint

    private func share(endpoint: String) throws -> String {
        try VaultSharePayload(name: "V", endpoint: endpoint, bucket: "b", accessKeyId: "a", secretAccessKey: "s", vaultPassword: "p").encoded()
    }

    func testShareRejectsPlainHTTPEndpoint() throws {
        XCTAssertThrowsError(try VaultSharePayload.decode(try share(endpoint: "http://minio.local:9000"))) {
            XCTAssertEqual($0 as? VaultSharePayload.ShareError, .invalidEndpoint)
        }
    }

    func testShareRejectsEndpointWithCredentials() throws {
        XCTAssertThrowsError(try VaultSharePayload.decode(try share(endpoint: "https://user:pw@minio.local:9000"))) {
            XCTAssertEqual($0 as? VaultSharePayload.ShareError, .invalidEndpoint)
        }
    }

    func testShareRejectsEndpointWithoutHost() throws {
        XCTAssertThrowsError(try VaultSharePayload.decode(try share(endpoint: "https://"))) {
            XCTAssertEqual($0 as? VaultSharePayload.ShareError, .invalidEndpoint)
        }
        XCTAssertThrowsError(try VaultSharePayload.decode(try share(endpoint: "not a url")))
    }

    func testShareAcceptsHTTPSEndpoint() throws {
        let p = try VaultSharePayload.decode(try share(endpoint: "https://s3.example.invalid:9000"))
        XCTAssertEqual(p.endpoint, "https://s3.example.invalid:9000")
        XCTAssertNotNil(VaultSharePayload.ShareError.invalidEndpoint.errorDescription)
    }

    // MARK: Writes

    func testFailedDirectoryCreateLeavesNoVisibleFolder() async throws {
        let store = FlakyStore()
        let s = try await openVault(store)
        store.failPut = { $0.hasSuffix("dirid.c9r") }
        do {
            _ = try await s.createDirectory(parentDirId: "", cleartextName: "Half")
            XCTFail("create must fail when dirid.c9r cannot be written")
        } catch {}
        XCTAssertFalse(store.objects.keys.contains { $0.hasSuffix("/dir.c9r") }, "dir.c9r must be written last")
        let v1 = try await s.list()
        XCTAssertTrue(v1.isEmpty)
        store.failPut = { _ in false }
        let made = try await s.createDirectory(parentDirId: "", cleartextName: "Half")
        let v2 = try await s.list()
        XCTAssertEqual(v2.map(\.cleartextName), ["Half"])
        XCTAssertNotNil(made.dirId)
    }

    func testFailedShortenedDirectoryCreateLeavesNoVisibleFolder() async throws {
        let store = FlakyStore()
        let s = try await openVault(store)
        let long = String(repeating: "folder name ", count: 18)
        store.failPut = { $0.hasSuffix("name.c9s") }
        do {
            _ = try await s.createDirectory(parentDirId: "", cleartextName: long)
            XCTFail("create must fail when name.c9s cannot be written")
        } catch {}
        XCTAssertFalse(store.objects.keys.contains { $0.hasSuffix("/dir.c9r") })
        store.failPut = { _ in false }
        _ = try await s.createDirectory(parentDirId: "", cleartextName: long)
        let v3 = try await s.list()
        XCTAssertEqual(v3.map(\.cleartextName), [long.trimmingCharacters(in: .whitespaces)])
    }

    func testShortenedFileStaysListedWhenContentsDeleteFails() async throws {
        let store = FlakyStore()
        let s = try await openVault(store)
        let long = String(repeating: "long file name ", count: 15) + ".txt"
        let src = try tempFile("keep me")
        defer { try? FileManager.default.removeItem(at: src) }
        let node = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: long, contentsURL: src)
        XCTAssertTrue(node.cipherName.hasSuffix(".c9s"))
        store.failDelete = { $0.hasSuffix("contents.c9r") }
        do {
            try await s.deleteFile(node: node)
            XCTFail("delete must report the failed contents delete")
        } catch {}
        let v4 = try await s.list()
        XCTAssertEqual(v4.map(\.cleartextName), [long], "name.c9s must survive a failed contents delete")
        store.failDelete = { _ in false }
        try await s.deleteFile(node: node)
        let v5 = try await s.list()
        XCTAssertTrue(v5.isEmpty)
        XCTAssertFalse(store.objects.keys.contains { $0.hasSuffix("name.c9s") })
    }

    func testShortenedDirectoryDeleteRemovesNameFile() async throws {
        let store = FlakyStore()
        let s = try await openVault(store)
        let long = String(repeating: "folder name ", count: 18).trimmingCharacters(in: .whitespaces)
        let dir = try await s.createDirectory(parentDirId: "", cleartextName: long)
        XCTAssertTrue(store.objects.keys.contains { $0.hasSuffix("name.c9s") })
        try await s.deleteDirectory(node: dir)
        XCTAssertFalse(store.objects.keys.contains { $0.hasSuffix("name.c9s") || $0.hasSuffix("/dir.c9r") })
    }

    func testRecursiveDeleteRefusesAFolderPointingAtTheRoot() async throws {
        let store = FlakyStore()
        let s = try await openVault(store)
        let src = try tempFile("precious")
        defer { try? FileManager.default.removeItem(at: src) }
        _ = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "precious.txt", contentsURL: src)
        let evil = try await s.createDirectory(parentDirId: "", cleartextName: "evil")
        // A hostile bucket rewrites the (unauthenticated) dir.c9r to the root's id.
        store.objects[evil.ciphertextKey] = Data()
        let listed = try await s.list().first { $0.cleartextName == "evil" }
        let node = try XCTUnwrap(listed)
        XCTAssertEqual(node.dirId, "")
        do {
            try await s.deleteDirectory(node: node, recursive: true)
            XCTFail("a folder pointing at the root must not be deleted recursively")
        } catch VaultError.invalidPath {}
        let v6 = try await s.list()
        XCTAssertTrue(v6.contains { $0.cleartextName == "precious.txt" })
    }

    func testRecursiveDeleteStopsOnADirectoryCycle() async throws {
        let store = FlakyStore()
        let s = try await openVault(store)
        let a = try await s.createDirectory(parentDirId: "", cleartextName: "A")
        let b = try await s.createDirectory(parentDirId: try XCTUnwrap(a.dirId), cleartextName: "B")
        // B's marker now points back at A: A → B → A → …
        store.objects[b.ciphertextKey] = Data(try XCTUnwrap(a.dirId).utf8)
        do {
            try await s.deleteDirectory(node: a, recursive: true)
            XCTFail("a cycle must stop the recursive delete")
        } catch VaultError.invalidPath {}
        let v7 = try await s.list()
        XCTAssertEqual(v7.map(\.cleartextName), ["A"])
    }

    func testRootNodeIsNeverDeleted() async throws {
        let s = try await openVault(FlakyStore())
        let root = VaultNode(cleartextName: "root", kind: .directory, cipherName: "x.c9r", parentDirId: "", dirId: "", ciphertextKey: "d/x/dir.c9r", size: nil, eTag: nil)
        do {
            try await s.deleteDirectory(node: root)
            XCTFail("the vault root is never a deletable folder")
        } catch VaultError.invalidPath {}
    }

    func testSiblingKeyReplacesOnlyTheLastComponent() {
        XCTAssertEqual(VaultSession.siblingKey(of: "pfx/d/AB/CD/x.c9s/contents.c9r", leaf: "contents.c9r", sibling: "name.c9s"), "pfx/d/AB/CD/x.c9s/name.c9s")
        XCTAssertEqual(VaultSession.siblingKey(of: "dir.c9r-vault/d/AB/x.c9s/dir.c9r", leaf: "dir.c9r", sibling: "name.c9s"), "dir.c9r-vault/d/AB/x.c9s/name.c9s")
        XCTAssertNil(VaultSession.siblingKey(of: "d/AB/x.c9r", leaf: "dir.c9r", sibling: "name.c9s"))
        XCTAssertNil(VaultSession.siblingKey(of: "notdir.c9r", leaf: "dir.c9r", sibling: "name.c9s"))
    }

    // MARK: Export file

    func testExportSealUsesFreshSaltEveryTime() throws {
        let payload = VaultExportPayload(profile: VaultProfile(name: "V", settings: VaultSettings(), usesLegacyStorage: false), s3SecretKey: "s", vaultPassword: "p")
        let a = try VaultExportFile.seal(payload, passphrase: "passphrase-1", iterations: VaultExportFile.minIterations)
        let b = try VaultExportFile.seal(payload, passphrase: "passphrase-1", iterations: VaultExportFile.minIterations)
        XCTAssertNotEqual(a, b)
        func salt(_ d: Data) throws -> String {
            let o = try XCTUnwrap(try JSONSerialization.jsonObject(with: d) as? [String: Any])
            return try XCTUnwrap((o["kdf"] as? [String: Any])?["salt"] as? String)
        }
        XCTAssertNotEqual(try salt(a), try salt(b))
        XCTAssertNotEqual(Data(base64Encoded: try salt(a)), Data(count: 16))
        XCTAssertEqual(try VaultExportFile.open(a, passphrase: "passphrase-1").vaultPassword, "p")
    }
}

/// An in-memory store whose PUTs / DELETEs can be made to fail per key.
final class FlakyStore: ObjectStore, @unchecked Sendable {
    private let inner = InMemoryStore(objects: [:])
    private let lock = NSLock()
    private var _failPut: @Sendable (String) -> Bool = { _ in false }
    private var _failDelete: @Sendable (String) -> Bool = { _ in false }
    var failPut: @Sendable (String) -> Bool {
        get { lock.withLock { _failPut } }
        set { lock.withLock { _failPut = newValue } }
    }
    var failDelete: @Sendable (String) -> Bool {
        get { lock.withLock { _failDelete } }
        set { lock.withLock { _failDelete = newValue } }
    }
    var objects: [String: Data] {
        get { inner.objects }
        set { inner.objects = newValue }
    }

    func getObject(key: String) async throws -> Data { try await inner.getObject(key: key) }
    func getObject(key: String, to fileURL: URL) async throws { try await inner.getObject(key: key, to: fileURL) }
    func listImmediate(prefix: String) async throws -> PrefixListing { try await inner.listImmediate(prefix: prefix) }
    func putObject(key: String, data: Data) async throws {
        if failPut(key) { throw ObjectStoreError.transport("injected PUT failure for \(key)") }
        try await inner.putObject(key: key, data: data)
    }
    func putObject(key: String, from fileURL: URL) async throws {
        try await putObject(key: key, data: try Data(contentsOf: fileURL))
    }
    func deleteObject(key: String) async throws {
        if failDelete(key) { throw ObjectStoreError.transport("injected DELETE failure for \(key)") }
        try await inner.deleteObject(key: key)
    }
}

/// Answers every request with a plain (non-HTTP) URLResponse.
final class NonHTTPURLProtocol: URLProtocol {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func startLoading() {
        let response = URLResponse(url: request.url!, mimeType: nil, expectedContentLength: 0, textEncodingName: nil)
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data())
        client?.urlProtocolDidFinishLoading(self)
    }
    override func stopLoading() {}
}
