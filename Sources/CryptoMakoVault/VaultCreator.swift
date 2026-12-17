import CryptomatorCryptoLib
import CryptoMakoS3
import Foundation

/// Creates a new, standard Cryptomator vault (format 8, SIV_GCM) in an empty
/// bucket/prefix: `masterkey.cryptomator` (scrypt N = 2^15, r = 8, Cryptomator's
/// defaults and inside `ScryptPolicy`), a signed `vault.cryptomator` and the root
/// directory `d/XX/YYYY…/dirid.c9r`. Byte-compatible with stock Cryptomator.
///
/// Never overwrites: it refuses when any vault file or anything under `d/`
/// already exists at the prefix, and checks each key again right before writing
/// it. The only object it ever deletes is its own freshly uploaded write-check file.
public enum VaultCreator {
    public static let scryptCostParam = 1 << 15
    public static let minimumPasswordLength = 8

    public enum Probe: Equatable, Sendable {
        /// No vault files at the prefix: a new vault can be created here.
        case empty
        /// `vault.cryptomator` is there: add (open) the existing vault.
        case existingVault
        /// Some vault files exist but not a complete vault: refuse to create.
        case partialVault([String])
    }

    public enum CreateError: Error, LocalizedError, Equatable {
        case notEmpty([String])
        case weakPassword(String)
        case verifyFailed(String)
        /// The write check could not upload its test object. Nothing was created.
        case notWritable(String)
        /// The test object was uploaded but could not be deleted; `leftover` is its key.
        case notDeletable(reason: String, leftover: String)

        public var errorDescription: String? {
            switch self {
            case .notEmpty(let keys):
                return "Vault files already exist at this location (\(keys.joined(separator: ", "))). Nothing was changed."
            case .weakPassword(let why):
                return why
            case .verifyFailed(let why):
                return "The new vault was written but could not be opened again (\(why)). Nothing was deleted."
            case .notWritable(let why):
                return "\(why) Nothing was created."
            case .notDeletable(let why, let leftover):
                return "\(why) No vault was created. A small test file (\(leftover)) was left in the bucket; delete it once the key has delete rights, or leave it, it does no harm."
            }
        }
    }

    /// What is at `location` right now.
    public static func probe(store: any ObjectStore, location: VaultLocation) async throws -> Probe {
        let found = try await existingVaultKeys(store: store, location: location)
        if found.contains("vault.cryptomator") { return .existingVault }
        return found.isEmpty ? .empty : .partialVault(found)
    }

    /// Relative names of vault files present at the prefix.
    static func existingVaultKeys(store: any ObjectStore, location: VaultLocation) async throws -> [String] {
        var found: [String] = []
        for name in ["vault.cryptomator", "masterkey.cryptomator"] where try await exists(store: store, key: location.key(name)) {
            found.append(name)
        }
        let d = try await store.listImmediate(prefix: location.key("d/"))
        if !d.objects.isEmpty || !d.commonPrefixes.isEmpty { found.append("d/") }
        return found
    }

    private static func exists(store: any ObjectStore, key: String) async throws -> Bool {
        do {
            _ = try await store.headObject(key: key)
            return true
        } catch ObjectStoreError.notFound {
            return false
        } catch VaultError.store(.notFound) {
            return false
        }
    }

    /// Name prefix of the write check's temporary object (a fresh UUID follows).
    public static let writeCheckPrefix = ".cryptomako-write-check-"

    /// Cheap preflight before any vault file is written: put a tiny, uniquely named object under
    /// the prefix and delete it again. Run only after the prefix was found free of vault files;
    /// it never touches an existing object (the name is new and checked first), so a read-only
    /// key fails here, with a clear message, instead of halfway through creating the vault.
    public static func checkWriteAccess(store: any ObjectStore, location: VaultLocation) async throws {
        let name = writeCheckPrefix + UUID().uuidString.lowercased()
        let key = location.key(name)
        if try await exists(store: store, key: key) { throw CreateError.notEmpty([name]) }
        do {
            try await store.putObject(key: key, data: Data("CryptoMako write check; safe to delete.\n".utf8))
        } catch {
            throw CreateError.notWritable(S3ErrorExplainer.humanReadable(error, bucket: location.bucket))
        }
        do {
            try await store.deleteObject(key: key)
        } catch {
            throw CreateError.notDeletable(
                reason: S3ErrorExplainer.humanReadable(error, bucket: location.bucket),
                leftover: key
            )
        }
    }

    /// nil = acceptable. Not a strength meter, just the hard floor.
    public static func passwordProblem(_ password: String, confirm: String) -> String? {
        if password.count < minimumPasswordLength {
            return "Use at least \(minimumPasswordLength) characters."
        }
        if password != confirm { return "The passwords don't match." }
        return nil
    }

    /// Creates the vault and proves it opens with the normal unlock path.
    /// Returns the unlocked session (its `config.jti` names the Finder domain).
    public static func create(
        store: any ObjectStore,
        location: VaultLocation,
        passphrase: String
    ) async throws -> VaultSession {
        guard !passphrase.isEmpty else { throw CreateError.weakPassword("Enter a password.") }
        let existing = try await existingVaultKeys(store: store, location: location)
        guard existing.isEmpty else { throw CreateError.notEmpty(existing) }
        try await checkWriteAccess(store: store, location: location)

        let masterkey = try Masterkey.createNew()
        let masterJSON = try MasterkeyFile.lock(
            masterkey: masterkey,
            vaultVersion: 999,
            passphrase: passphrase,
            scryptCostParam: scryptCostParam
        )
        try ScryptPolicy.check(masterkeyFileData: masterJSON)
        let token = try VaultJWT.sign(
            header: ["alg": "HS256", "typ": "JWT", "kid": "masterkeyfile:masterkey.cryptomator"],
            payload: [
                "format": 8,
                "shorteningThreshold": 220,
                "cipherCombo": CryptorScheme.sivGcm.rawValue,
                "jti": UUID().uuidString.lowercased(),
            ],
            rawKey: masterkey.rawKey
        )

        // Root directory marker. Stock Cryptomator writes the directory-ID backup
        // encrypted; for the root the ID is empty, so it is an encrypted empty file.
        let cryptor = Cryptor(masterkey: masterkey, scheme: .sivGcm)
        let rootPrefix = try DirLayout.ciphertextDirectoryPrefix(prefix: location.prefix, cryptor: cryptor, dirId: "")
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("cryptomako-create-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }
        let clear = tmp.appendingPathComponent("dirid")
        let cipher = tmp.appendingPathComponent("dirid.c9r")
        try Data().write(to: clear)
        try cryptor.encryptContentChecked(from: clear, to: cipher)
        let diridData = try Data(contentsOf: cipher)

        // masterkey first: a crash after it leaves a partial vault that probe()
        // reports (and create refuses), never a vault.cryptomator without a key.
        for (key, data) in [
            (location.key("masterkey.cryptomator"), masterJSON),
            (location.key("vault.cryptomator"), Data(token.utf8)),
            (rootPrefix + "dirid.c9r", diridData),
        ] {
            if try await exists(store: store, key: key) { throw CreateError.notEmpty([key]) }
            try await store.putObject(key: key, data: data)
        }

        do {
            return try await VaultSession.unlock(location: location, passphrase: passphrase, store: store)
        } catch {
            throw CreateError.verifyFailed(error.localizedDescription)
        }
    }
}
