import CryptoMakoS3
@testable import CryptoMakoVault
import Foundation
import XCTest

/// fixtures/interop/cryptomator was written by stock Cryptomator (cryptofs 2.13.0).
final class StockCryptomatorVaultTests: XCTestCase {
    private func unlock() async throws -> (VaultSession, URL) {
        let dir = interopFixture("cryptomator")
        let pass = try String(contentsOf: dir.appendingPathComponent("PASSWORD.txt"), encoding: .utf8)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let vault = dir.appendingPathComponent("vault")
        let location = VaultLocation(endpoint: URL(string: "http://127.0.0.1:9000")!, region: "us-east-1", bucket: "b", prefix: "", accessKey: "k")
        return (try await VaultSession.unlock(location: location, passphrase: pass, store: DirectoryObjectStore(root: vault)), vault)
    }

    func testStockVaultOpensOnMac() async throws {
        let (s, _) = try await unlock()
        let expected: [String: String] = [
            "/hello.txt": "hello cryptomako\n",
            "/caf\u{e9} r\u{e9}sum\u{e9}.txt": "accents\n",
            "/notes/todo.md": "buy milk\nwalk the dog\n",
            "/" + String(repeating: "long-name-", count: 18) + "end.txt": "long\n",
            "/empty.txt": "",
        ]
        for (path, text) in expected {
            let data = try await s.cat(cleartextPath: path)
            XCTAssertEqual(data, Data(text.utf8), path)
        }
        let deeper = try await s.resolve(cleartextPath: "/notes/deeper")
        XCTAssertEqual(deeper.kind, .directory)
        let longDir = try await s.resolve(cleartextPath: "/" + String(repeating: "long-dir-", count: 20) + "end")
        XCTAssertEqual(longDir.kind, .directory)
        XCTAssertTrue(longDir.cipherName.hasSuffix("=.c9s"), "Cryptomator pads .c9s names")
    }

    func testStockDirIdBackupsAreEncryptedAndDecrypt() async throws {
        let (s, vault) = try await unlock()
        var folders: [(id: String, prefix: String)] = [("", "")]
        var i = 0
        while i < folders.count {
            let id = folders[i].id
            for child in try await s.list(dirId: id) where child.kind == .directory {
                folders.append((try XCTUnwrap(child.dirId), ""))
            }
            i += 1
        }
        XCTAssertEqual(folders.count, 4)
        for (id, _) in folders {
            let prefix = try s.withCryptor { try DirLayout.ciphertextDirectoryPrefix(prefix: "", cryptor: s.cryptor, dirId: id) }
            let data = try Data(contentsOf: vault.appendingPathComponent(prefix + "dirid.c9r"))
            XCTAssertEqual(data.count, id.isEmpty ? 96 : 132, "id \(id)")
            XCTAssertEqual(s.readDirIdBackup(data), id)
        }
    }
}
