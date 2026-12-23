import CryptoMakoS3
@testable import CryptoMakoVault
import XCTest

final class S3ErrorExplainerTests: XCTestCase {
    private let minioAccessDenied = """
    <?xml version="1.0" encoding="UTF-8"?>
    <Error><Code>AccessDenied</Code><Message>Access Denied.</Message><Key>masterkey.cryptomator</Key><BucketName>vault</BucketName><Resource>/vault/masterkey.cryptomator</Resource><RequestId>18A</RequestId><HostId>dd9</HostId></Error>
    """

    func testParsesErrorXML() {
        let body = S3ErrorBody.parse(Data(minioAccessDenied.utf8))
        XCTAssertEqual(body, S3ErrorBody(code: "AccessDenied", message: "Access Denied.", bucketName: "vault"))
        XCTAssertEqual(body?.summary, "AccessDenied: Access Denied.")
    }

    func testNonErrorXMLIsNotAnErrorBody() {
        XCTAssertNil(S3ErrorBody.parse(Data("<ListBucketResult><Name>vault</Name></ListBucketResult>".utf8)))
        XCTAssertNil(S3ErrorBody.parse(Data("not xml".utf8)))
    }

    func testLegacyRawXMLMessageIsExplained() {
        // The exact pre-1.2.2 text from the Add Vault sheet (body cut at 512 bytes).
        let raw = "access denied for masterkey.cryptomator (HTTP 403) " + minioAccessDenied.prefix(300)
        let detail = S3ErrorExplainer.detail(fromTransportMessage: raw)
        XCTAssertEqual(detail?.status, 403)
        XCTAssertEqual(detail?.code, "AccessDenied")
        XCTAssertEqual(detail?.key, "masterkey.cryptomator")
        let text = S3ErrorExplainer.humanReadable(ObjectStoreError.transport(raw), bucket: "vault")
        XCTAssertFalse(text.contains("<"), text)
    }

    func testAccessDeniedOnPutSaysReadOnlyKeyNeedsReadwrite() {
        let message = "access denied for masterkey.cryptomator (HTTP 403, PUT) AccessDenied: Access Denied."
        let detail = S3ErrorExplainer.detail(fromTransportMessage: message)
        XCTAssertEqual(detail, S3FailureDetail(status: 403, method: "PUT", key: "masterkey.cryptomator", code: "AccessDenied", message: "Access Denied."))
        let text = S3ErrorExplainer.humanReadable(ObjectStoreError.transport(message), bucket: "vault")
        XCTAssertTrue(text.contains("can read bucket “vault” but isn't allowed to write"), text)
        XCTAssertTrue(text.contains("s3:PutObject"), text)
        XCTAssertTrue(text.contains("s3:DeleteObject"), text)
        XCTAssertTrue(text.contains("readwrite policy"), text)
        XCTAssertFalse(text.contains("<"), text)
    }

    func testAccessDeniedOnDeleteMentionsDelete() {
        let text = S3ErrorExplainer.explain(S3FailureDetail(status: 403, method: "DELETE", key: "x", code: "AccessDenied"), bucket: "vault")
        XCTAssertTrue(text.contains("isn't allowed to delete"), text)
    }

    func testAccessDeniedOnReadAndBodylessHead() {
        let read = S3ErrorExplainer.explain(S3FailureDetail(status: 403, method: "GET", code: "AccessDenied"), bucket: "vault")
        XCTAssertTrue(read.contains("isn't allowed to read"), read)
        let head = S3ErrorExplainer.humanReadable(
            ObjectStoreError.transport("access denied for vault.cryptomator (HTTP 403, HEAD)"), bucket: "vault")
        XCTAssertTrue(head.contains("isn't allowed to read"), head)
    }

    func testSignatureInvalidKeyNoSuchBucket() {
        let sig = S3ErrorExplainer.humanReadable(
            ObjectStoreError.transport("access denied for d/ (HTTP 403, GET) SignatureDoesNotMatch: The request signature we calculated does not match"),
            bucket: "vault")
        XCTAssertTrue(sig.contains("secret key doesn't match"), sig)
        let key = S3ErrorExplainer.humanReadable(
            ObjectStoreError.transport("access denied for d/ (HTTP 403, GET) InvalidAccessKeyId: The Access Key Id you provided does not exist in our records."),
            bucket: "vault")
        XCTAssertTrue(key.contains("doesn't recognize this access key"), key)
        let bucket = S3ErrorExplainer.humanReadable(
            ObjectStoreError.transport("HTTP 404 for d/ (GET) NoSuchBucket: The specified bucket does not exist"),
            bucket: "vualt")
        XCTAssertTrue(bucket.contains("Bucket “vualt” doesn't exist"), bucket)
    }

    func testNonS3NotFoundExplains404AndReverseProxyRouting() {
        let getText = S3ErrorExplainer.humanReadable(
            ObjectStoreError.transport("HTTP 404 for d/ (GET) NonS3Response: text/html (nginx/1.27.4)"),
            bucket: "vault"
        )
        XCTAssertTrue(getText.contains("HTTP 404"), getText)
        XCTAssertTrue(getText.contains("not an S3 API response"), getText)
        XCTAssertTrue(getText.contains("nginx/1.27.4"), getText)
        XCTAssertTrue(getText.contains("endpoint URL"), getText)
        XCTAssertTrue(getText.contains("Host header"), getText)
        XCTAssertTrue(getText.contains("reverse proxy"), getText)
        XCTAssertFalse(getText.contains("<"), getText)

        let rawHtml404 = S3ErrorExplainer.humanReadable(
            ObjectStoreError.transport("HTTP 404 for d/ (GET) <html><title>404 Not Found</title></html>"),
            bucket: "vault"
        )
        XCTAssertTrue(rawHtml404.contains("HTTP 404"), rawHtml404)
        XCTAssertTrue(rawHtml404.contains("not an S3 API response"), rawHtml404)
        XCTAssertFalse(rawHtml404.contains("<"), rawHtml404)
    }

    func testUnknownCodeAndNonHTTPErrorsPassThrough() {
        let other = S3ErrorExplainer.humanReadable(
            ObjectStoreError.transport("HTTP 503 for k (PUT) SlowDown: Please reduce your request rate."), bucket: "vault")
        XCTAssertEqual(other, "The S3 server returned HTTP 503 for PUT k: SlowDown: Please reduce your request rate.")
        let net = ObjectStoreError.transport("NSURLErrorDomain -1001: The request timed out.")
        XCTAssertEqual(S3ErrorExplainer.humanReadable(net, bucket: "vault"), "NSURLErrorDomain -1001: The request timed out.")
        XCTAssertEqual(S3ErrorExplainer.humanReadable(VaultCreator.CreateError.weakPassword("short"), bucket: "vault"), "short")
    }
}

/// Store whose writes fail like a read-only MinIO key; optionally only deletes fail.
private final class RestrictedStore: ObjectStore, @unchecked Sendable {
    let inner: InMemoryStore
    let denyPut: Bool
    let denyDelete: Bool
    var puts: [String] = []
    var deletes: [String] = []

    init(objects: [String: Data] = [:], denyPut: Bool = false, denyDelete: Bool = false) {
        inner = InMemoryStore(objects: objects)
        self.denyPut = denyPut
        self.denyDelete = denyDelete
    }

    func getObject(key: String) async throws -> Data { try await inner.getObject(key: key) }
    func getObject(key: String, to fileURL: URL) async throws { try await inner.getObject(key: key, to: fileURL) }
    func listImmediate(prefix: String) async throws -> PrefixListing { try await inner.listImmediate(prefix: prefix) }
    func putObject(key: String, data: Data) async throws {
        puts.append(key)
        if denyPut { throw ObjectStoreError.transport("access denied for \(key) (HTTP 403, PUT) AccessDenied: Access Denied.") }
        try await inner.putObject(key: key, data: data)
    }
    func deleteObject(key: String) async throws {
        deletes.append(key)
        if denyDelete { throw ObjectStoreError.transport("access denied for \(key) (HTTP 403, DELETE) AccessDenied: Access Denied.") }
        try await inner.deleteObject(key: key)
    }
}

final class VaultCreatorWriteCheckTests: XCTestCase {
    private func location(_ prefix: String = "family/") -> VaultLocation {
        VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: prefix, accessKey: "k")
    }

    func testReadOnlyKeyFailsBeforeAnyVaultFileIsWritten() async throws {
        let store = RestrictedStore(objects: ["family/keep.txt": Data("keep".utf8)], denyPut: true)
        do {
            _ = try await VaultCreator.create(store: store, location: location(), passphrase: "correct horse battery")
            XCTFail("expected notWritable")
        } catch let VaultCreator.CreateError.notWritable(why) {
            XCTAssertTrue(why.contains("isn't allowed to write"), why)
            let text = VaultCreator.CreateError.notWritable(why).localizedDescription
            XCTAssertTrue(text.hasSuffix("Nothing was created."), text)
            XCTAssertFalse(text.contains("<"))
        }
        XCTAssertEqual(store.puts.count, 1)
        XCTAssertTrue(store.puts[0].hasPrefix("family/" + VaultCreator.writeCheckPrefix))
        XCTAssertTrue(store.deletes.isEmpty)
        XCTAssertEqual(Array(store.inner.objects.keys), ["family/keep.txt"])
    }

    func testDeleteDeniedReportsLeftoverAndCreatesNothing() async throws {
        let store = RestrictedStore(denyDelete: true)
        do {
            _ = try await VaultCreator.create(store: store, location: location(), passphrase: "correct horse battery")
            XCTFail("expected notDeletable")
        } catch let VaultCreator.CreateError.notDeletable(why, leftover) {
            XCTAssertTrue(why.contains("isn't allowed to delete"), why)
            XCTAssertTrue(leftover.hasPrefix("family/" + VaultCreator.writeCheckPrefix))
        }
        XCTAssertEqual(store.inner.objects.count, 1, "only the write-check object")
        XCTAssertNil(store.inner.objects["family/masterkey.cryptomator"])
    }

    func testWriteCheckCleansUpAndOnlyTouchesItsOwnObject() async throws {
        let store = RestrictedStore(objects: ["family/keep.txt": Data("keep".utf8)])
        _ = try await VaultCreator.create(store: store, location: location(), passphrase: "correct horse battery")
        XCTAssertEqual(store.deletes.count, 1)
        XCTAssertTrue(store.deletes[0].hasPrefix("family/" + VaultCreator.writeCheckPrefix))
        XCTAssertEqual(store.inner.objects["family/keep.txt"], Data("keep".utf8))
        XCTAssertFalse(store.inner.objects.keys.contains { $0.contains(VaultCreator.writeCheckPrefix) })
    }

    func testWriteCheckNotRunWhenVaultFilesExist() async throws {
        let store = RestrictedStore(objects: ["family/masterkey.cryptomator": Data("{}".utf8)])
        do {
            _ = try await VaultCreator.create(store: store, location: location(), passphrase: "correct horse battery")
            XCTFail("expected notEmpty")
        } catch VaultCreator.CreateError.notEmpty {}
        XCTAssertTrue(store.puts.isEmpty)
        XCTAssertTrue(store.deletes.isEmpty)
    }
}
