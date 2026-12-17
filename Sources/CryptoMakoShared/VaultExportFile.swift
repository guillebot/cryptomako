import CommonCrypto
import CryptoKit
import Foundation

// MARK: - Export / import a vault connection (1.2.11)

/// ".cryptomako-vault": one vault's connection (profile + S3 secret key + vault
/// password), encrypted with an export passphrase. Used to move a vault to another
/// Mac when the password is only in this Mac's Keychain.
///
/// File layout (UTF-8 JSON, no plaintext secrets):
/// {
///   "format": "cryptomako-vault", "version": 1,
///   "kdf": {"algorithm": "pbkdf2-hmac-sha256", "iterations": 600000, "salt": <base64, 16 bytes>},
///   "cipher": "aes-256-gcm",
///   "sealed": <base64 of AES.GCM combined: 12-byte nonce | ciphertext | 16-byte tag>
/// }
/// The header fields (format, version, kdf, cipher) are the AES-GCM additional
/// authenticated data, so changing them fails decryption. The plaintext is a JSON
/// VaultExportPayload.
public enum VaultExportFile {
    public static let fileExtension = "cryptomako-vault"
    public static let format = "cryptomako-vault"
    public static let version = 1
    public static let kdfAlgorithm = "pbkdf2-hmac-sha256"
    public static let cipher = "aes-256-gcm"
    /// OWASP recommendation for PBKDF2-HMAC-SHA256 (2023+).
    public static let defaultIterations = 600_000
    /// Refuse files that ask for absurd work (corrupt or hostile file).
    public static let maxIterations = 10_000_000
    public static let minIterations = 100_000
    public static let minPassphraseLength = 8

    public enum ExportError: Error, LocalizedError, Equatable {
        case passphraseTooShort
        case passphrasesDiffer
        /// Not a .cryptomako-vault file, or damaged.
        case corrupt(String)
        case unsupportedVersion(Int)
        /// AES-GCM authentication failed: wrong passphrase, or the file was changed.
        case wrongPassphraseOrDamaged

        public var errorDescription: String? {
            switch self {
            case .passphraseTooShort:
                return "Use an export passphrase of at least \(VaultExportFile.minPassphraseLength) characters."
            case .passphrasesDiffer:
                return "The two passphrases are not the same."
            case .corrupt(let why):
                return "This is not a readable CryptoMako vault export: \(why)."
            case .unsupportedVersion(let v):
                return "This export uses format version \(v), which this version of CryptoMako can't read. Update CryptoMako."
            case .wrongPassphraseOrDamaged:
                return "Wrong passphrase, or the file is damaged."
            }
        }
    }

    public static func checkPassphrase(_ passphrase: String, confirmation: String) throws {
        guard passphrase == confirmation else { throw ExportError.passphrasesDiffer }
        guard passphrase.count >= minPassphraseLength else { throw ExportError.passphraseTooShort }
    }

    // MARK: Encrypt / decrypt

    public static func seal(_ payload: VaultExportPayload, passphrase: String, iterations: Int = defaultIterations) throws -> Data {
        var salt = Data(count: 16)
        let status = salt.withUnsafeMutableBytes { buf in
            SecRandomCopyBytes(kSecRandomDefault, buf.count, buf.baseAddress!)
        }
        // Never seal with a predictable (all-zero) salt.
        guard status == errSecSuccess else { throw ExportError.corrupt("no secure random bytes available") }
        let header = Header(
            format: format, version: version,
            kdf: .init(algorithm: kdfAlgorithm, iterations: iterations, salt: salt.base64EncodedString()),
            cipher: cipher
        )
        let key = try deriveKey(passphrase: passphrase, salt: salt, iterations: iterations)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        let plaintext = try encoder.encode(payload)
        let sealed = try AES.GCM.seal(plaintext, using: key, authenticating: try header.authenticatedData())
        guard let combined = sealed.combined else { throw ExportError.corrupt("encryption failed") }
        let file = Envelope(header: header, sealed: combined.base64EncodedString())
        let out = JSONEncoder()
        out.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        return try out.encode(file)
    }

    public static func open(_ data: Data, passphrase: String) throws -> VaultExportPayload {
        guard data.count <= 1_000_000 else { throw ExportError.corrupt("the file is too large") }
        let envelope: Envelope
        do {
            envelope = try JSONDecoder().decode(Envelope.self, from: data)
        } catch {
            throw ExportError.corrupt("it isn't a CryptoMako vault export")
        }
        let header = envelope.header
        guard header.format == format else { throw ExportError.corrupt("it isn't a CryptoMako vault export") }
        guard header.version == version else { throw ExportError.unsupportedVersion(header.version) }
        guard header.kdf.algorithm == kdfAlgorithm, header.cipher == cipher else {
            throw ExportError.corrupt("unsupported encryption")
        }
        guard (minIterations...maxIterations).contains(header.kdf.iterations) else {
            throw ExportError.corrupt("invalid key derivation settings")
        }
        guard let salt = Data(base64Encoded: header.kdf.salt), salt.count >= 16 else {
            throw ExportError.corrupt("invalid salt")
        }
        guard let combined = Data(base64Encoded: envelope.sealed), combined.count > 12 + 16 else {
            throw ExportError.corrupt("invalid encrypted data")
        }
        let key = try deriveKey(passphrase: passphrase, salt: salt, iterations: header.kdf.iterations)
        let plaintext: Data
        do {
            let box = try AES.GCM.SealedBox(combined: combined)
            plaintext = try AES.GCM.open(box, using: key, authenticating: try header.authenticatedData())
        } catch {
            throw ExportError.wrongPassphraseOrDamaged
        }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        do {
            return try decoder.decode(VaultExportPayload.self, from: plaintext)
        } catch {
            throw ExportError.corrupt("its contents can't be read")
        }
    }

    static func deriveKey(passphrase: String, salt: Data, iterations: Int) throws -> SymmetricKey {
        let pw = Array(passphrase.precomposedStringWithCompatibilityMapping.utf8)
        var derived = [UInt8](repeating: 0, count: 32)
        let status = salt.withUnsafeBytes { saltBuf -> Int32 in
            CCKeyDerivationPBKDF(
                CCPBKDFAlgorithm(kCCPBKDF2),
                pw.map { Int8(bitPattern: $0) }, pw.count,
                saltBuf.bindMemory(to: UInt8.self).baseAddress, salt.count,
                CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256),
                UInt32(iterations),
                &derived, derived.count
            )
        }
        guard status == kCCSuccess else { throw ExportError.corrupt("key derivation failed") }
        return SymmetricKey(data: derived)
    }

    // MARK: Envelope

    struct Header: Codable {
        struct KDF: Codable {
            var algorithm: String
            var iterations: Int
            var salt: String
        }
        var format: String
        var version: Int
        var kdf: KDF
        var cipher: String

        /// Canonical bytes authenticated with the ciphertext.
        func authenticatedData() throws -> Data {
            let e = JSONEncoder()
            e.outputFormatting = [.sortedKeys]
            return try e.encode(self)
        }
    }

    struct Envelope: Codable {
        var header: Header
        var sealed: String

        private enum CodingKeys: String, CodingKey { case format, version, kdf, cipher, sealed }

        init(header: Header, sealed: String) {
            self.header = header
            self.sealed = sealed
        }

        init(from decoder: Decoder) throws {
            header = try Header(from: decoder)
            sealed = try decoder.container(keyedBy: CodingKeys.self).decode(String.self, forKey: .sealed)
        }

        func encode(to encoder: Encoder) throws {
            var c = encoder.container(keyedBy: CodingKeys.self)
            try c.encode(header.format, forKey: .format)
            try c.encode(header.version, forKey: .version)
            try c.encode(header.kdf, forKey: .kdf)
            try c.encode(header.cipher, forKey: .cipher)
            try c.encode(sealed, forKey: .sealed)
        }
    }
}

/// What an export holds: the profile (without its id or File Provider domain, which
/// belong to the Mac it came from) and both secrets.
public struct VaultExportPayload: Codable, Equatable, Sendable {
    public var name: String
    public var finderName: String?
    public var settings: VaultSettings
    public var removeFromMacWhenLocked: Bool
    public var s3SecretKey: String
    public var vaultPassword: String
    public var exportedAt: Date
    /// App version that wrote it (information only).
    public var exportedBy: String?

    public init(
        profile: VaultProfile,
        s3SecretKey: String,
        vaultPassword: String,
        exportedAt: Date = Date(),
        exportedBy: String? = nil
    ) {
        name = profile.name
        finderName = profile.finderName
        settings = profile.settings
        removeFromMacWhenLocked = profile.removeFromMacWhenLocked
        self.s3SecretKey = s3SecretKey
        self.vaultPassword = vaultPassword
        // Whole seconds, like vaults.json.
        self.exportedAt = Date(timeIntervalSince1970: exportedAt.timeIntervalSince1970.rounded(.down))
        self.exportedBy = exportedBy
    }

    private enum CodingKeys: String, CodingKey {
        case name, finderName, settings, removeFromMacWhenLocked, s3SecretKey, vaultPassword, exportedAt, exportedBy
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        name = try c.decode(String.self, forKey: .name)
        finderName = try c.decodeIfPresent(String.self, forKey: .finderName)
        settings = try c.decode(VaultSettings.self, forKey: .settings)
        removeFromMacWhenLocked = try c.decodeIfPresent(Bool.self, forKey: .removeFromMacWhenLocked) ?? false
        s3SecretKey = try c.decodeIfPresent(String.self, forKey: .s3SecretKey) ?? ""
        vaultPassword = try c.decodeIfPresent(String.self, forKey: .vaultPassword) ?? ""
        exportedAt = try c.decodeIfPresent(Date.self, forKey: .exportedAt) ?? Date(timeIntervalSince1970: 0)
        exportedBy = try c.decodeIfPresent(String.self, forKey: .exportedBy)
    }
}

/// Import planning: always a new, non-legacy profile with a fresh id, so its
/// Keychain items are the per-vault ones (suffixed with the id) and never the
/// legacy names an existing legacy vault uses.
public enum VaultImportPlanner {
    public struct Plan: Equatable, Sendable {
        public var profile: VaultProfile
        public var s3SecretKey: String
        public var vaultPassword: String
        /// Notes for the user (renamed to avoid a clash).
        public var notes: [String]
    }

    public static func plan(
        _ payload: VaultExportPayload,
        existing: [VaultProfile],
        newID: String = UUID().uuidString,
        now: Date = Date()
    ) -> Plan {
        var notes: [String] = []
        let wantedName = VaultFinderName.normalize(payload.name)
        let name = VaultFinderName.uniquified(wantedName.isEmpty ? "Imported vault" : wantedName, others: existing.map(\.name))
        if name != wantedName { notes.append("Named “\(name)” because “\(wantedName)” is already used.") }

        // Imports never inherit a bare "CryptoMako" or a "CryptoMako - " prefix from
        // the source: without a usable custom name, Finder gets the vault name (1.2.12).
        var finderName = VaultFinderName.storedFinderName(payload.finderName)
        let othersShown = existing.map(\.effectiveFinderName)
        let shown = VaultFinderName.effectiveFinderName(custom: finderName, vaultName: name)
        if othersShown.contains(where: { VaultFinderName.folderKey($0) == VaultFinderName.folderKey(shown) }) {
            let base = String(shown.prefix(VaultFinderName.finderNameMaxLength - 3))
            let unique = uniquifyFinderName(base, others: othersShown)
            notes.append("Finder shows “\(unique)” because “\(shown)” is already used.")
            finderName = unique
        }
        let profile = VaultProfile(
            id: newID,
            name: name,
            settings: payload.settings,
            domainIdentifier: nil,
            usesLegacyStorage: false,
            addedAt: now,
            removeFromMacWhenLocked: payload.removeFromMacWhenLocked,
            finderName: finderName
        )
        return Plan(profile: profile, s3SecretKey: payload.s3SecretKey, vaultPassword: payload.vaultPassword, notes: notes)
    }

    static func uniquifyFinderName(_ base: String, others: [String]) -> String {
        let keys = Set(others.map(VaultFinderName.folderKey))
        if !keys.contains(VaultFinderName.folderKey(base)) { return base }
        var n = 2
        while true {
            let candidate = "\(base) \(n)"
            if !keys.contains(VaultFinderName.folderKey(candidate)) { return candidate }
            n += 1
        }
    }

    /// Suggested file name for an export.
    public static func suggestedFileName(vaultName: String) -> String {
        var safe = vaultName.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "/", with: "-")
            .replacingOccurrences(of: ":", with: "-")
        if safe.isEmpty { safe = "Vault" }
        return "CryptoMako-\(safe).\(VaultExportFile.fileExtension)"
    }
}
