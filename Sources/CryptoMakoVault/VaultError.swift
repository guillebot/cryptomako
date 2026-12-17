import Foundation
import CryptoMakoS3

public enum VaultError: Error, LocalizedError {
    case unlockFailed
    case unsupportedFormat(Int)
    case unsupportedCipherCombo(String)
    case missingVaultConfig
    case missingMasterkey
    case invalidJWT
    case pathNotFound(String)
    case notAFile(String)
    case notADirectory(String)
    case invalidPath(String)
    case invalidName(name: String, reason: String)
    case unsafeKeyDerivation(String)
    case alreadyExists(String)
    case directoryNotEmpty(String)
    case store(ObjectStoreError)
    /// The file changed on the server since it was read (or appeared there first).
    case conflict(String)
    /// Encrypted or decrypted content does not have the size format 8 requires
    /// (truncated download, damaged object, or a failed local write).
    case corruptContent(String)

    public var errorDescription: String? {
        switch self {
        case .conflict(let name):
            return "\(name) was changed on another device; your version was saved as a conflict copy"
        case .corruptContent(let detail):
            return "file content is damaged or incomplete: \(detail)"
        case .unlockFailed:
            return "unlock failed"
        case .unsupportedFormat(let format):
            return "unsupported vault format \(format)"
        case .unsupportedCipherCombo(let combo):
            return "unsupported cipherCombo \(combo)"
        case .missingVaultConfig:
            return "vault.cryptomator is missing"
        case .missingMasterkey:
            return "masterkey.cryptomator is missing"
        case .invalidJWT:
            return "unlock failed"
        case .pathNotFound(let path):
            return "path not found: \(path)"
        case .notAFile(let path):
            return "not a file: \(path)"
        case .notADirectory(let path):
            return "not a directory: \(path)"
        case .invalidPath(let path):
            return "invalid path: \(path)"
        case .invalidName(let name, let reason):
            let shown = name.unicodeScalars.map { $0.value < 0x20 || (0x7F...0x9F).contains($0.value) ? "?" : String($0) }.joined()
            return "invalid name \"\(shown)\": \(reason)"
        case .unsafeKeyDerivation(let detail):
            return "refusing to unlock: \(detail)"
        case .alreadyExists(let path):
            return "already exists: \(path)"
        case .directoryNotEmpty(let path):
            return "directory not empty: \(path)"
        case .store(let error):
            return error.localizedDescription
        }
    }
}
