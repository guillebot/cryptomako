import CryptoMakoS3
import Foundation

/// "Back up vault key…": copies `masterkey.cryptomator` and `vault.cryptomator`
/// from the vault root into a new local folder, byte for byte. The masterkey file
/// is still wrapped by the vault passphrase, so this never decrypts anything and
/// never needs the passphrase. Nothing here logs or returns file contents.
public enum VaultKeyBackup {
    public static let fileNames = ["masterkey.cryptomator", "vault.cryptomator"]

    public static let explanation =
        "These two files are useless without your vault passphrase, so they are safe to keep with your other backups. "
        + "Without them the vault can't be opened: if both this copy and the copy in the bucket are lost, the data in the vault is lost."

    public enum BackupError: Error, LocalizedError, Equatable {
        case missing(String)
        case empty(String)
        case verifyFailed(String)

        public var errorDescription: String? {
            switch self {
            case .missing(let name): return "\(name) was not found at the vault root."
            case .empty(let name): return "\(name) at the vault root is empty."
            case .verifyFailed(let name): return "The copy of \(name) did not match after writing."
            }
        }
    }

    /// `CryptoMako-<vault name>-key-backup-<yyyy-MM-dd>`; the name is made safe for a folder.
    public static func folderName(vaultName: String, date: Date, timeZone: TimeZone = .current) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = timeZone
        f.dateFormat = "yyyy-MM-dd"
        var safe = ""
        for scalar in vaultName.trimmingCharacters(in: .whitespacesAndNewlines).unicodeScalars {
            if scalar == "/" || scalar == ":" || scalar == "\\" || CharacterSet.controlCharacters.contains(scalar) {
                safe.append("-")
            } else {
                safe.unicodeScalars.append(scalar)
            }
        }
        while safe.hasPrefix(".") { safe.removeFirst() }
        if safe.isEmpty { safe = "Vault" }
        return "CryptoMako-\(safe)-key-backup-\(f.string(from: date))"
    }

    /// Downloads both files, then creates `<parent>/<folderName>` (or `… 2`, `… 3`
    /// if it exists; never overwrites) with mode 0700 and writes each file with
    /// mode 0600, then reads them back and compares. Returns the new folder.
    @discardableResult
    public static func write(
        store: any ObjectStore,
        location: VaultLocation,
        vaultName: String,
        into parent: URL,
        now: Date = Date()
    ) async throws -> URL {
        // Fetch first: a failure leaves nothing half-written on disk.
        var blobs: [(String, Data)] = []
        for name in fileNames {
            let data: Data
            do {
                data = try await store.getObject(key: location.key(name))
            } catch ObjectStoreError.notFound {
                throw BackupError.missing(name)
            }
            guard !data.isEmpty else { throw BackupError.empty(name) }
            blobs.append((name, data))
        }

        let fm = FileManager.default
        let base = folderName(vaultName: vaultName, date: now)
        var folder = parent.appendingPathComponent(base, isDirectory: true)
        var n = 2
        while fm.fileExists(atPath: folder.path) {
            folder = parent.appendingPathComponent("\(base) \(n)", isDirectory: true)
            n += 1
        }
        try fm.createDirectory(at: folder, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])

        for (name, data) in blobs {
            let url = folder.appendingPathComponent(name)
            // Created with 0600 from the start, so there is no window with wider permissions.
            guard fm.createFile(atPath: url.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
                throw CocoaError(.fileWriteUnknown, userInfo: [NSFilePathErrorKey: url.path])
            }
            try fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
            guard (try? Data(contentsOf: url)) == data else { throw BackupError.verifyFailed(name) }
        }
        return folder
    }
}
