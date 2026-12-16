import CryptomatorCryptoLib
import CryptoKit
import Foundation

enum DirLayout {
    static func ciphertextDirectoryPrefix(prefix: String, cryptor: Cryptor, dirId: String) throws -> String {
        let hash = try cryptor.encryptDirId(Data(dirId.utf8)).replacingOccurrences(of: "=", with: "")
        guard hash.count >= 3 else {
            throw VaultError.unlockFailed
        }
        let head = String(hash.prefix(2))
        let tail = String(hash.dropFirst(2))
        return prefix + "d/" + head + "/" + tail + "/"
    }

    /// "<base64url(SHA-1(name))>.c9s", padded with "=" like stock Cryptomator
    /// (cryptofs LongFileNameProvider). CryptoMako before 1.2.8 wrote it unpadded;
    /// readers accept both (see shortenedNameVariants).
    static func shortenedName(ciphertextFileName: String) -> String {
        let digest = Insecure.SHA1.hash(data: Data(ciphertextFileName.utf8))
        let b64 = Data(digest).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
        return b64 + ".c9s"
    }

    /// Padded (current) first, then the unpadded spelling older builds wrote.
    static func shortenedNameVariants(ciphertextFileName: String) -> [String] {
        let padded = shortenedName(ciphertextFileName: ciphertextFileName)
        let unpadded = padded.replacingOccurrences(of: "=", with: "")
        return padded == unpadded ? [padded] : [padded, unpadded]
    }
}
