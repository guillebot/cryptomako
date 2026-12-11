import CryptoMakoS3
import CryptoMakoVault
import Foundation
import XCTest

/// 1.0.25 "Back up vault key…": byte-for-byte copy, 0600 files, never overwrites.
final class VaultKeyBackupTests: XCTestCase {
    private var root: URL!
    private var vaultRoot: URL!
    private var dest: URL!

    override func setUpWithError() throws {
        root = FileManager.default.temporaryDirectory
            .appendingPathComponent("cm-keybackup-\(UUID().uuidString)", isDirectory: true)
        vaultRoot = root.appendingPathComponent("bucket", isDirectory: true)
        dest = root.appendingPathComponent("dest", isDirectory: true)
        try FileManager.default.createDirectory(at: vaultRoot, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: dest, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: root)
    }

    private let day = Date(timeIntervalSince1970: 1_797_000_000) // 2026-12-11 UTC

    private func seed(prefix: String = "") throws -> (master: Data, config: Data) {
        let dir = vaultRoot.appendingPathComponent(prefix, isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        // Arbitrary bytes (not valid UTF-8) prove the copy is raw, not re-encoded.
        var master = Data((0..<512).map { UInt8(truncatingIfNeeded: $0 &* 37 &+ 11) })
        master.append(contentsOf: [0xFF, 0xFE, 0x00, 0x0A, 0x0D])
        let config = Data("eyJhbGciOiJIUzI1NiJ9.e30.sig\n".utf8)
        try master.write(to: dir.appendingPathComponent("masterkey.cryptomator"))
        try config.write(to: dir.appendingPathComponent("vault.cryptomator"))
        return (master, config)
    }

    private func perms(_ url: URL) throws -> Int {
        (try FileManager.default.attributesOfItem(atPath: url.path)[.posixPermissions] as? NSNumber)?.intValue ?? -1
    }

    func testFolderName() {
        let utc = TimeZone(identifier: "UTC")!
        XCTAssertEqual(VaultKeyBackup.folderName(vaultName: "Work", date: day, timeZone: utc), "CryptoMako-Work-key-backup-2026-12-11")
        XCTAssertEqual(VaultKeyBackup.folderName(vaultName: "CryptoMako", date: day, timeZone: utc), "CryptoMako-CryptoMako-key-backup-2026-12-11")
        XCTAssertEqual(VaultKeyBackup.folderName(vaultName: "a/b:c", date: day, timeZone: utc), "CryptoMako-a-b-c-key-backup-2026-12-11")
        XCTAssertEqual(VaultKeyBackup.folderName(vaultName: "..hidden", date: day, timeZone: utc), "CryptoMako-hidden-key-backup-2026-12-11")
        XCTAssertEqual(VaultKeyBackup.folderName(vaultName: "  ", date: day, timeZone: utc), "CryptoMako-Vault-key-backup-2026-12-11")
        XCTAssertEqual(VaultKeyBackup.folderName(vaultName: "Fotos familia", date: day, timeZone: utc), "CryptoMako-Fotos familia-key-backup-2026-12-11")
    }

    func testCopiesBothFilesByteForByteWithOwnerOnlyPermissions() async throws {
        let (master, config) = try seed()
        let store = DirectoryObjectStore(root: vaultRoot)
        let folder = try await VaultKeyBackup.write(store: store, location: .local(), vaultName: "Work", into: dest, now: day)
        XCTAssertEqual(folder.deletingLastPathComponent().standardizedFileURL, dest.standardizedFileURL)
        XCTAssertTrue(folder.lastPathComponent.hasPrefix("CryptoMako-Work-key-backup-"))
        XCTAssertEqual(try Data(contentsOf: folder.appendingPathComponent("masterkey.cryptomator")), master)
        XCTAssertEqual(try Data(contentsOf: folder.appendingPathComponent("vault.cryptomator")), config)
        XCTAssertEqual(try perms(folder.appendingPathComponent("masterkey.cryptomator")), 0o600)
        XCTAssertEqual(try perms(folder.appendingPathComponent("vault.cryptomator")), 0o600)
        XCTAssertEqual(try perms(folder), 0o700)
        XCTAssertEqual(
            Set(try FileManager.default.contentsOfDirectory(atPath: folder.path)),
            ["masterkey.cryptomator", "vault.cryptomator"],
            "only the two key files, nothing decrypted"
        )
    }

    func testReadsFromTheVaultPrefix() async throws {
        let (master, _) = try seed(prefix: "backups/familia")
        let store = DirectoryObjectStore(root: vaultRoot)
        let folder = try await VaultKeyBackup.write(
            store: store, location: .local(prefix: "backups/familia"), vaultName: "F", into: dest, now: day
        )
        XCTAssertEqual(try Data(contentsOf: folder.appendingPathComponent("masterkey.cryptomator")), master)
    }

    func testNeverOverwritesAnEarlierBackup() async throws {
        let (master, _) = try seed()
        let store = DirectoryObjectStore(root: vaultRoot)
        let first = try await VaultKeyBackup.write(store: store, location: .local(), vaultName: "Work", into: dest, now: day)
        try Data("changed".utf8).write(to: vaultRoot.appendingPathComponent("masterkey.cryptomator"))
        let second = try await VaultKeyBackup.write(store: store, location: .local(), vaultName: "Work", into: dest, now: day)
        XCTAssertNotEqual(first, second)
        XCTAssertEqual(second.lastPathComponent, first.lastPathComponent + " 2")
        XCTAssertEqual(try Data(contentsOf: first.appendingPathComponent("masterkey.cryptomator")), master, "first copy untouched")
        let third = try await VaultKeyBackup.write(store: store, location: .local(), vaultName: "Work", into: dest, now: day)
        XCTAssertEqual(third.lastPathComponent, first.lastPathComponent + " 3")
    }

    func testMissingFileLeavesNothingBehind() async throws {
        try seed()
        try FileManager.default.removeItem(at: vaultRoot.appendingPathComponent("masterkey.cryptomator"))
        let store = DirectoryObjectStore(root: vaultRoot)
        do {
            _ = try await VaultKeyBackup.write(store: store, location: .local(), vaultName: "Work", into: dest, now: day)
            XCTFail("expected missing masterkey")
        } catch let error as VaultKeyBackup.BackupError {
            XCTAssertEqual(error, .missing("masterkey.cryptomator"))
        }
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: dest.path).isEmpty, "no partial folder")
    }

    func testEmptyFileIsRefused() async throws {
        try seed()
        try Data().write(to: vaultRoot.appendingPathComponent("vault.cryptomator"))
        let store = DirectoryObjectStore(root: vaultRoot)
        do {
            _ = try await VaultKeyBackup.write(store: store, location: .local(), vaultName: "Work", into: dest, now: day)
            XCTFail("expected empty")
        } catch let error as VaultKeyBackup.BackupError {
            XCTAssertEqual(error, .empty("vault.cryptomator"))
        }
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: dest.path).isEmpty)
    }

    func testErrorsAndNoteNeverCarryFileContents() {
        for e in [VaultKeyBackup.BackupError.missing("masterkey.cryptomator"), .empty("vault.cryptomator"), .verifyFailed("x")] {
            XCTAssertFalse((e.errorDescription ?? "").contains("eyJ"))
        }
        XCTAssertTrue(VaultKeyBackup.explanation.contains("passphrase"))
        XCTAssertTrue(VaultKeyBackup.explanation.contains("lost"))
    }
}
