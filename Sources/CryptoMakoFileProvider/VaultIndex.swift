import CryptoMakoS3
import CryptoMakoShared
import CryptoMakoVault
import FileProvider
import Foundation
import OSLog

/// The extension has no console of its own; `log stream --predicate
/// 'subsystem == "net.gschimmel.cryptomako"'` is the only practical way to see
/// why an unlock failed, since every failure has to surface as `notAuthenticated`.
let log = CMLog(category: "fileprovider")

/// Owns the unlocked `VaultSession` and a `DirectoryIndex` for **one** File
/// Provider domain. Each domain is one vault (`VaultProfile`, found by domain
/// identifier in `vaults.json`); its lock gate, Keychain items and settings are
/// that vault's only. A domain no vault claims is refused (fail closed).
actor VaultIndex {
    private let domainIdentifier: String

    /// Where the lock state and the unlocked session come from. Production reads the
    /// app-group lock file and unlocks from vaults.json + Keychain; tests inject both
    /// so the same lock gate below runs against an in-memory vault.
    struct Backend: Sendable {
        /// Nil means missing or unreadable, which the gate treats as locked.
        var lockState: @Sendable () -> VaultLockState?
        var unlock: @Sendable () async throws -> VaultSession
    }

    private let backend: Backend?

    init(domainIdentifier: String) {
        self.domainIdentifier = domainIdentifier
        self.backend = nil
    }

    /// Tests only: the lock gate is unchanged, only its inputs are injected.
    init(domainIdentifier: String, backend: Backend) {
        self.domainIdentifier = domainIdentifier
        self.backend = backend
    }

    private func currentLockState() -> VaultLockState? {
        if let backend { return backend.lockState() }
        let resolved = resolve()
        // Orphan domains have no lock file of their own: nil = locked.
        return resolved.known ? VaultLockState.load(from: resolved.files.lockState) : nil
    }

    private var cachedSession: VaultSession?
    /// `VaultLockState.token` the cached session was unlocked under.
    private var cachedToken: String?
    private var index: DirectoryIndex?
    /// Last logged Keychain failure signature so repeated retries do not flood os_log.
    private var lastCredentialFailure: String?

    /// Every content, listing, and write path goes through here. While the app is
    /// locked (or the lock file is missing/unreadable) the extension refuses before
    /// touching the Keychain or decrypting anything, and drops any cached session.
    func session() async throws -> VaultSession {
        let state = try requireAppUnlocked()
        if let cachedSession, cachedToken == state.token {
            return cachedSession
        }
        cachedSession = nil
        cachedToken = nil
        index = nil
        let unlocked = try await (backend?.unlock ?? unlock)()
        // The app may have locked while we were unlocking: re-check before caching.
        guard VaultLockState.cachedSessionValid(cachedToken: state.token, current: currentLockState()) else {
            log.info?.notice("vault locked in the app during extension unlock; refusing")
            throw NSFileProviderError(.notAuthenticated)
        }
        cachedSession = unlocked
        cachedToken = state.token
        index = DirectoryIndex(session: unlocked)
        return unlocked
    }

    /// What this domain serves. Re-read on every check so a vault added, renamed
    /// or removed in the app takes effect without restarting the extension.
    private struct Resolved {
        var settings: VaultSettings?
        var files: VaultStateFiles
        /// False for an orphan domain (no vault claims it): never serve.
        var known: Bool
        /// Vault profile ID for per-vault transfer metrics (nil before vaults.json exists).
        var vaultID: String? = nil
    }

    private func resolve() -> Resolved {
        guard let store = VaultProfilesStore.load() else {
            // App not yet launched after upgrading from a single-vault install.
            return Resolved(settings: VaultSettings.load(), files: .legacy(), known: true)
        }
        guard let profile = store.profile(forDomainIdentifier: domainIdentifier) else {
            return Resolved(settings: nil, files: .orphan(domainIdentifier: domainIdentifier), known: false)
        }
        return Resolved(settings: profile.settings, files: profile.stateFiles(), known: true, vaultID: profile.id)
    }

    private func requireAppUnlocked() throws -> VaultLockState {
        let state = currentLockState()
        guard VaultLockState.extensionMayServe(state), let state else {
            if cachedSession != nil {
                log.info?.notice("vault locked in the app; dropping cached extension session")
            }
            cachedSession = nil
            cachedToken = nil
            index = nil
            throw NSFileProviderError(.notAuthenticated)
        }
        return state
    }

    /// Drop listing cache only. Keep the unlocked session so we do not re-hit
    /// Keychain / S3 unlock after every create/modify/delete.
    func invalidateListing() {
        index = nil
    }

    /// Full teardown (domain tear-down / lock). Clears session and listings.
    func invalidate() {
        cachedSession = nil
        cachedToken = nil
        index = nil
        lastCredentialFailure = nil
    }

    func children(of dirId: String) async throws -> [VaultNode] {
        try await directoryIndex().children(of: dirId)
    }

    func directoryInfo(dirId: String, hintParent: String? = nil) async throws -> DirectoryIndex.DirInfo? {
        try await directoryIndex().directoryInfo(dirId: dirId, hintParent: hintParent)
    }

    func file(parentDirId: String, cipherName: String) async throws -> VaultNode? {
        try await directoryIndex().file(parentDirId: parentDirId, cipherName: cipherName)
    }

    private func directoryIndex() async throws -> DirectoryIndex {
        let unlocked = try await session()
        if let index {
            return index
        }
        let rebuilt = DirectoryIndex(session: unlocked)
        index = rebuilt
        return rebuilt
    }

    private static func describeKeychainError(_ error: Error) -> String {
        if let storeError = error as? CredentialStore.StoreError {
            switch storeError {
            case .notFound:
                return "notFound (errSecItemNotFound / \(errSecItemNotFound))"
            case .unhandled(let status):
                return "OSStatus \(status)"
            }
        }
        let ns = error as NSError
        return "\(ns.domain) \(ns.code)"
    }

    private func logCredentialFailure(kind: String, reason: String) {
        let signature = "\(kind):\(reason)"
        guard lastCredentialFailure != signature else { return }
        lastCredentialFailure = signature
        log.error?.error("no \(kind, privacy: .public) available (\(reason, privacy: .public))")
    }

    /// Reads the passphrase from the Keychain access group shared with the host app.
    private func vaultPassword(account: String) throws -> String {
        let value: String
        do {
            value = try CredentialStore.readSharedOrLocal(account: account)
        } catch {
            logCredentialFailure(kind: "vault password", reason: Self.describeKeychainError(error))
            throw NSFileProviderError(.notAuthenticated)
        }
        guard !value.isEmpty else {
            logCredentialFailure(kind: "vault password", reason: "empty")
            throw NSFileProviderError(.notAuthenticated)
        }
        return value
    }

    private func unlock() async throws -> VaultSession {
        let resolved = resolve()
        guard resolved.known, let settings = resolved.settings else {
            log.error?.error("no vault claims this Finder domain; refusing")
            throw NSFileProviderError(.notAuthenticated)
        }
        let password = try vaultPassword(account: resolved.files.passwordAccount)

        // Product File Provider is remote-only. Local mode is for CLI/tests — mounting
        // a local vault would encourage CloudStorage materialization as if it were the vault.
        if settings.isLocal {
            log.error?.error("File Provider refuses Local storage mode (remote-only product)")
            throw NSFileProviderError(.notAuthenticated)
        }

        guard settings.isComplete, let endpoint = URL(string: settings.endpoint) else {
            log.error?.error("settings incomplete for S3")
            throw NSFileProviderError(.notAuthenticated)
        }
        let secretKey: String
        do {
            secretKey = try CredentialStore.readSharedOrLocal(account: resolved.files.secretKeyAccount)
        } catch {
            logCredentialFailure(kind: "S3 secret key", reason: Self.describeKeychainError(error))
            throw NSFileProviderError(.notAuthenticated)
        }
        guard !secretKey.isEmpty else {
            logCredentialFailure(kind: "S3 secret key", reason: "empty")
            throw NSFileProviderError(.notAuthenticated)
        }
        lastCredentialFailure = nil
        let netPrefs = AppPreferences.load()
        let proxyPassword = try? CredentialStore.readSharedOrLocal(
            account: AppIdentifiers.proxyPasswordAccount
        )
        let store = try S3ObjectStore(
            settings: S3Settings(
                endpoint: endpoint,
                region: settings.region,
                bucket: settings.bucket,
                accessKey: settings.accessKey,
                secretKey: secretKey,
                pathStyle: true
            ),
            configureSession: { netPrefs.applyProxy(to: $0, password: proxyPassword) }
        )
        let location = VaultLocation(
            endpoint: endpoint,
            region: settings.region,
            bucket: settings.bucket,
            prefix: settings.prefix,
            accessKey: settings.accessKey
        )
        let session: VaultSession
        do {
            session = try await VaultSession.unlock(location: location, passphrase: password, store: store)
        } catch {
            log.error?.error("S3 unlock failed: \(error.localizedDescription, privacy: .private(mask: .hash))")
            throw NSFileProviderError(.notAuthenticated)
        }
        // The domain identifier is `cryptomako.<jti>`: never serve a different vault
        // under this domain (settings edited to point elsewhere, or a wrong mapping).
        guard let jti = session.config.jti,
              AppIdentifiers.domainIdentifier(jti: jti) == domainIdentifier
        else {
            log.error?.error("vault id does not match this Finder domain; refusing")
            try? await store.shutdown()
            throw NSFileProviderError(.notAuthenticated)
        }
        session.metricsVaultID = resolved.vaultID
        return session
    }
}
