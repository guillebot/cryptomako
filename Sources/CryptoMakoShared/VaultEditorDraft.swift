import Foundation

/// Autosaved, non-secret contents of the Add Vault / Edit Connection sheet, so
/// switching apps (or anything else that tears the sheet down) never loses what
/// was typed. Deliberately has no field for the secret key or the vault
/// password: those live only in `VaultEditorSecrets` (process memory).
public struct VaultEditorDraft: Codable, Equatable, Sendable {
    public var settings: VaultSettings
    public var name: String
    public var nameEdited: Bool
    public var unlockNow: Bool

    public init(settings: VaultSettings, name: String = "", nameEdited: Bool = false, unlockNow: Bool = true) {
        self.settings = settings
        self.name = name
        self.nameEdited = nameEdited
        self.unlockNow = unlockNow
    }
}

/// UserDefaults-backed draft store. Key per sheet: "add" or "edit.<vaultID>".
public struct VaultEditorDraftStore: Sendable {
    public static let keyPrefix = "vaultEditorDraft.v1."
    private let suiteName: String?

    /// `suiteName` nil = standard defaults (tests pass a throwaway suite).
    public init(suiteName: String? = nil) {
        self.suiteName = suiteName
    }

    private var defaults: UserDefaults {
        suiteName.flatMap(UserDefaults.init(suiteName:)) ?? .standard
    }

    public static func key(forVaultID id: String?) -> String {
        keyPrefix + (id.map { "edit.\($0)" } ?? "add")
    }

    public func load(vaultID: String?) -> VaultEditorDraft? {
        guard let data = defaults.data(forKey: Self.key(forVaultID: vaultID)) else { return nil }
        return try? JSONDecoder().decode(VaultEditorDraft.self, from: data)
    }

    public func save(_ draft: VaultEditorDraft, vaultID: String?) {
        guard let data = try? JSONEncoder().encode(draft) else { return }
        defaults.set(data, forKey: Self.key(forVaultID: vaultID))
    }

    public func clear(vaultID: String?) {
        defaults.removeObject(forKey: Self.key(forVaultID: vaultID))
    }
}

/// Secret fields of an open editor sheet, kept only in memory (never written to
/// disk or defaults) so they survive the sheet being rebuilt while the app runs.
@MainActor
public final class VaultEditorSecrets {
    public struct Values: Equatable, Sendable {
        public var secretKey = ""
        public var password = ""
        public var confirmPassword = ""
        public var acknowledgedNoRecovery = false
        public init() {}
        public var isEmpty: Bool { self == Values() }
    }

    public static let shared = VaultEditorSecrets()
    private var values: [String: Values] = [:]

    public init() {}

    public func get(vaultID: String?) -> Values {
        values[VaultEditorDraftStore.key(forVaultID: vaultID)] ?? Values()
    }

    public func set(_ v: Values, vaultID: String?) {
        let key = VaultEditorDraftStore.key(forVaultID: vaultID)
        if v.isEmpty { values[key] = nil } else { values[key] = v }
    }

    public func clear(vaultID: String?) {
        values[VaultEditorDraftStore.key(forVaultID: vaultID)] = nil
    }
}
