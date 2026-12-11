import Foundation

/// App-group lock flag shared by the host app and the File Provider extension.
///
/// The extension must not unlock the vault (read the password from the Keychain,
/// decrypt names or contents) on its own while the app is locked. The app writes
/// this file on Lock / Unlock / launch; the extension checks it before every
/// session use and fails closed: a missing, unreadable, or locked state means
/// "refuse". Each Unlock mints a new token, so a session the extension cached
/// before a Lock is never reused after it.
public struct VaultLockState: Codable, Equatable, Sendable {
    public var locked: Bool
    /// Random per Unlock; empty while locked.
    public var token: String
    public var changedAt: Date

    public init(locked: Bool, token: String, changedAt: Date = Date()) {
        self.locked = locked
        self.token = token
        self.changedAt = changedAt
    }

    public static func lockedNow() -> VaultLockState {
        VaultLockState(locked: true, token: "")
    }

    public static func unlockedNow() -> VaultLockState {
        VaultLockState(locked: false, token: UUID().uuidString)
    }

    // MARK: - Policy (pure)

    /// Whether the extension may serve vault content for `state`. Fail closed.
    public static func extensionMayServe(_ state: VaultLockState?) -> Bool {
        guard let state else { return false }
        return !state.locked && !state.token.isEmpty
    }

    /// Whether a session the extension cached under `cachedToken` is still valid.
    public static func cachedSessionValid(cachedToken: String?, current: VaultLockState?) -> Bool {
        guard extensionMayServe(current), let cachedToken, let current else { return false }
        return cachedToken == current.token
    }

    // MARK: - Storage (app group)

    public static var fileURL: URL? {
        FileManager.default
            .containerURL(forSecurityApplicationGroupIdentifier: AppIdentifiers.appGroup)?
            .appendingPathComponent("vault-lock-state.json")
    }

    /// Nil when missing or unreadable (callers treat nil as locked).
    public static func load(from url: URL? = fileURL) -> VaultLockState? {
        guard let url, let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder().decode(VaultLockState.self, from: data)
    }

    /// Writes `state` atomically with owner-only permissions.
    public static func save(_ state: VaultLockState, to url: URL? = fileURL) throws {
        guard let url else { throw CocoaError(.fileNoSuchFile) }
        let data = try JSONEncoder().encode(state)
        try data.write(to: url, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
    }

    /// Lock: best effort, but never leaves a stale "unlocked" file behind. If the
    /// write fails the file is removed, which the extension also treats as locked.
    @discardableResult
    public static func markLocked(at url: URL? = fileURL) -> Bool {
        do {
            try save(lockedNow(), to: url)
            return true
        } catch {
            if let url { try? FileManager.default.removeItem(at: url) }
            return false
        }
    }

    /// Unlock: returns the new state, or nil when it could not be written (the
    /// extension then keeps refusing, which is the safe direction).
    @discardableResult
    public static func markUnlocked(at url: URL? = fileURL) -> VaultLockState? {
        let state = unlockedNow()
        do {
            try save(state, to: url)
            return state
        } catch {
            return nil
        }
    }
}
