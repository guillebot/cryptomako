import CryptomatorCryptoLib
@testable import CryptoMakoVault
import XCTest

/// ContentSizeCheck: guards around cryptolib-swift 1.1.0, which ignores write
/// failures and short reads (fixed upstream in 2.0/3.0).
final class ContentSizeCheckTests: XCTestCase {
    private let password = "correct horse battery"
    private var tmp: URL!

    override func setUpWithError() throws {
        tmp = FileManager.default.temporaryDirectory.appendingPathComponent("csc-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: tmp)
    }

    private func cryptor() throws -> Cryptor {
        let mk = Masterkey.createFromRaw(rawKey: [UInt8](repeating: 7, count: 64))
        return Cryptor(masterkey: mk, scheme: .sivGcm)
    }

    func testRoundTripSizesAreExact() throws {
        let c = try cryptor()
        for size in [0, 1, 32 * 1024 - 1, 32 * 1024, 32 * 1024 + 1, 100_000] {
            let clear = tmp.appendingPathComponent("c\(size)")
            let cipher = tmp.appendingPathComponent("x\(size)")
            let back = tmp.appendingPathComponent("b\(size)")
            let data = Data((0..<size).map { UInt8($0 & 0xFF) })
            try data.write(to: clear)
            try c.encryptContentChecked(from: clear, to: cipher)
            XCTAssertEqual(try ContentSizeCheck.fileSize(cipher), ContentSizeCheck.expectedCiphertextSize(cleartextSize: size, cryptor: c))
            XCTAssertEqual(ContentSizeCheck.expectedCleartextSize(ciphertextSize: try ContentSizeCheck.fileSize(cipher), cryptor: c), size)
            try c.decryptContentChecked(from: cipher, to: back)
            XCTAssertEqual(try Data(contentsOf: back), data)
        }
    }

    /// Stock Cryptomator encrypts an empty file as header + one empty chunk (nonce + tag),
    /// e.g. the root dirid.c9r (96 bytes). That size is valid and decrypts to 0 bytes.
    func testHeaderPlusEmptyChunkIsAcceptedAsEmptyFile() throws {
        let c = try cryptor()
        let overhead = c.calculateCiphertextSize(1) - 1
        XCTAssertEqual(ContentSizeCheck.expectedCleartextSize(ciphertextSize: c.fileHeaderSize + overhead, cryptor: c), 0)
        let full = c.calculateCiphertextSize(32 * 1024)
        XCTAssertEqual(ContentSizeCheck.expectedCleartextSize(ciphertextSize: c.fileHeaderSize + full + overhead, cryptor: c), 32 * 1024)
        XCTAssertNil(ContentSizeCheck.expectedCleartextSize(ciphertextSize: c.fileHeaderSize + overhead - 1, cryptor: c))
    }

    func testImpossibleCiphertextSizesAreRefusedBeforeDecrypting() throws {
        let c = try cryptor()
        XCTAssertNil(ContentSizeCheck.expectedCleartextSize(ciphertextSize: 0, cryptor: c))
        XCTAssertNil(ContentSizeCheck.expectedCleartextSize(ciphertextSize: c.fileHeaderSize - 1, cryptor: c))
        // A last chunk no longer than nonce + tag holds no data: no valid file ends like that.
        XCTAssertNil(ContentSizeCheck.expectedCleartextSize(ciphertextSize: c.fileHeaderSize + 10, cryptor: c))
        XCTAssertEqual(ContentSizeCheck.expectedCleartextSize(ciphertextSize: c.fileHeaderSize, cryptor: c), 0)
    }

    func testTruncatedCiphertextIsRefusedAndLeavesNoCleartext() throws {
        let c = try cryptor()
        let clear = tmp.appendingPathComponent("clear")
        let cipher = tmp.appendingPathComponent("cipher")
        try Data(repeating: 0x41, count: 70_000).write(to: clear)
        try c.encryptContentChecked(from: clear, to: cipher)
        let full = try Data(contentsOf: cipher)
        for cut in [1, c.fileHeaderSize - 1, c.fileHeaderSize + 5] {
            let truncated = tmp.appendingPathComponent("t\(cut)")
            let out = tmp.appendingPathComponent("o\(cut)")
            try full.prefix(cut).write(to: truncated)
            XCTAssertThrowsError(try c.decryptContentChecked(from: truncated, to: out)) {
                guard case VaultError.corruptContent = $0 else { return XCTFail("\($0)") }
            }
            XCTAssertFalse(FileManager.default.fileExists(atPath: out.path))
        }
    }

    func testTamperedChunkFailsAuthenticationAndLeavesNoCleartext() throws {
        let c = try cryptor()
        let clear = tmp.appendingPathComponent("clear")
        let cipher = tmp.appendingPathComponent("cipher")
        try Data(repeating: 0x42, count: 1000).write(to: clear)
        try c.encryptContentChecked(from: clear, to: cipher)
        var bytes = try Data(contentsOf: cipher)
        bytes[bytes.count - 20] ^= 0xFF
        try bytes.write(to: cipher)
        let out = tmp.appendingPathComponent("out")
        XCTAssertThrowsError(try c.decryptContentChecked(from: cipher, to: out))
        XCTAssertFalse(FileManager.default.fileExists(atPath: out.path))
    }

    func testFetchOfATruncatedObjectFailsClosed() async throws {
        let store = InMemoryStore(objects: [:])
        let loc = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "vault", prefix: "", accessKey: "k")
        _ = try await VaultCreator.create(store: store, location: loc, passphrase: password)
        let s = try await VaultSession.unlock(location: loc, passphrase: password, store: store)
        let src = tmp.appendingPathComponent("src")
        try Data(repeating: 0x43, count: 50_000).write(to: src)
        let node = try await s.createOrOverwriteFile(parentDirId: "", cleartextName: "big.bin", contentsURL: src)
        store.objects[node.ciphertextKey] = store.objects[node.ciphertextKey]!.prefix(40)
        let out = tmp.appendingPathComponent("out")
        do {
            try await s.fetch(node: node, to: out)
            XCTFail("a truncated object must not decrypt")
        } catch VaultError.corruptContent {}
        XCTAssertFalse(FileManager.default.fileExists(atPath: out.path))
        XCTAssertNotNil(VaultError.corruptContent("x").errorDescription)
    }
}
