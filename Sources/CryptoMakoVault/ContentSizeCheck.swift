import CryptomatorCryptoLib
import Foundation

/// Size checks around cryptolib-swift 1.1.0 content encryption.
///
/// cryptolib-swift 1.1.0 ignores the result of every OutputStream write and accepts
/// short reads, so a disk-full or I/O error produces a truncated file that is still
/// reported as success, and a truncated ciphertext (shorter than the header, or a last
/// chunk shorter than its nonce + tag) can crash the decrypting process. Upstream fixed
/// both in 2.0.0/3.0.0, which change the API to async. Until CryptoMako moves to 3.x,
/// every content encrypt/decrypt goes through these checks: the output must have the
/// exact size format 8 defines for the input, and a ciphertext whose size no valid file
/// can have is refused before decryption starts (fail closed).
enum ContentSizeCheck {
    static func fileSize(_ url: URL) throws -> Int {
        let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
        guard let size = (attributes[.size] as? NSNumber)?.intValue else {
            throw VaultError.corruptContent("size of \(url.lastPathComponent) is unknown")
        }
        return size
    }

    /// Ciphertext size (header included) of a cleartext of `cleartextSize` bytes.
    static func expectedCiphertextSize(cleartextSize: Int, cryptor: Cryptor) -> Int {
        cryptor.fileHeaderSize + cryptor.calculateCiphertextSize(cleartextSize)
    }

    /// Cleartext size of a ciphertext of `ciphertextSize` bytes (header included), or
    /// nil when no valid format-8 file has that size.
    static func expectedCleartextSize(ciphertextSize: Int, cryptor: Cryptor) -> Int? {
        guard ciphertextSize >= cryptor.fileHeaderSize else { return nil }
        let payload = ciphertextSize - cryptor.fileHeaderSize
        // A last chunk of exactly nonce + tag holds zero cleartext bytes. Stock Cryptomator
        // writes one for an empty file (the root dirid.c9r is 68 + 28 bytes); cryptolib
        // 1.1.0's calculateCleartextSize rejects that size, so it is handled here.
        let overhead = cryptor.calculateCiphertextSize(1) - 1
        let cipherChunk = cryptor.calculateCiphertextSize(32 * 1024)
        if overhead > 0, cipherChunk > overhead, payload % cipherChunk == overhead {
            return try? cryptor.calculateCleartextSize(payload - overhead)
        }
        return try? cryptor.calculateCleartextSize(payload)
    }
}

extension Cryptor {
    /// `encryptContent`, then verify the ciphertext has exactly the expected size.
    func encryptContentChecked(from cleartextURL: URL, to ciphertextURL: URL) throws {
        let clearSize = try ContentSizeCheck.fileSize(cleartextURL)
        try encryptContent(from: cleartextURL, to: ciphertextURL)
        let expected = ContentSizeCheck.expectedCiphertextSize(cleartextSize: clearSize, cryptor: self)
        let actual = try ContentSizeCheck.fileSize(ciphertextURL)
        guard actual == expected else {
            try? FileManager.default.removeItem(at: ciphertextURL)
            throw VaultError.corruptContent("encryption wrote \(actual) of \(expected) bytes")
        }
        guard try ContentSizeCheck.fileSize(cleartextURL) == clearSize else {
            try? FileManager.default.removeItem(at: ciphertextURL)
            throw VaultError.corruptContent("the file changed while it was being encrypted")
        }
    }

    /// Refuse a ciphertext no valid file can have, `decryptContent`, then verify the
    /// cleartext has exactly the expected size. A partial cleartext is removed.
    func decryptContentChecked(from ciphertextURL: URL, to cleartextURL: URL) throws {
        let cipherSize = try ContentSizeCheck.fileSize(ciphertextURL)
        guard let expected = ContentSizeCheck.expectedCleartextSize(ciphertextSize: cipherSize, cryptor: self) else {
            throw VaultError.corruptContent("ciphertext of \(cipherSize) bytes is truncated or damaged")
        }
        do {
            try decryptContent(from: ciphertextURL, to: cleartextURL)
        } catch {
            try? FileManager.default.removeItem(at: cleartextURL)
            throw error
        }
        let actual = try ContentSizeCheck.fileSize(cleartextURL)
        guard actual == expected else {
            try? FileManager.default.removeItem(at: cleartextURL)
            throw VaultError.corruptContent("decryption wrote \(actual) of \(expected) bytes")
        }
    }
}
