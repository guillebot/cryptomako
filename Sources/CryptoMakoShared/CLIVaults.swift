import Foundation

/// Vault profiles for the command-line tool: `~/.config/cryptomako/vaults.json`,
/// the same `VaultProfilesStore` model the app uses (the app's own list lives in
/// the App Group container; the CLI only reads that one, never writes it).
///
/// Migration: the single-vault CLI config `~/.config/cryptomako/poc.json` becomes
/// vault #1 ("CryptoMako"), flagged `usesLegacyStorage`, and its settings keep
/// being read live from poc.json (the app mirrors its vault #1 there), so nothing
/// has to be re-entered. Idempotent: an existing vaults.json is never rewritten
/// by the migration.
///
/// Secrets never go in the file. Per vault the CLI reads
/// `CRYPTOMAKO_PASSWORD_<NAME>` / `CRYPTOMAKO_SECRET_KEY_<NAME>` (NAME = vault
/// name upper-cased, non-alphanumerics → `_`) and falls back to the unsuffixed
/// variables the single-vault CLI used.
public enum CLIVaults {
    public static var defaultStoreURL: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".config/cryptomako/vaults.json")
    }

    public enum Failure: Error, LocalizedError, Equatable {
        case notFound(String)
        case ambiguous(String)
        case invalidName(String)
        case noVaults

        public var errorDescription: String? {
            switch self {
            case .notFound(let q): return "no vault named “\(q)” (see: cryptomako vaults list)"
            case .ambiguous(let q): return "“\(q)” matches more than one vault; use its id"
            case .invalidName(let why): return why
            case .noVaults: return "no vaults yet (cryptomako vaults add …)"
            }
        }
    }

    /// Load, or migrate poc.json into vault #1 on first use.
    public static func loadOrMigrate(
        storeURL: URL = defaultStoreURL,
        pocURL: URL = VaultSettings.cliConfigURL,
        newID: () -> String = { UUID().uuidString },
        now: Date = Date()
    ) throws -> VaultProfilesStore {
        try VaultProfilesStore.loadOrMigrate(
            storeURL: storeURL,
            legacySettings: { legacySettings(pocURL: pocURL) },
            newID: newID,
            now: now
        ).store
    }

    static func legacySettings(pocURL: URL) -> VaultSettings? {
        guard let data = try? Data(contentsOf: pocURL) else { return nil }
        if let s = try? JSONDecoder().decode(VaultSettings.self, from: data) { return s }
        guard let poc = try? JSONDecoder().decode(PocConfig.self, from: data) else { return nil }
        return VaultSettings(
            endpoint: poc.endpoint ?? "",
            region: poc.region ?? "us-east-1",
            bucket: poc.bucket ?? "",
            prefix: poc.prefix ?? "",
            accessKey: poc.accessKey ?? ""
        )
    }

    /// Settings to connect with: vault #1 follows poc.json live.
    public static func settings(for profile: VaultProfile, pocURL: URL = VaultSettings.cliConfigURL) -> VaultSettings {
        if profile.usesLegacyStorage, let live = legacySettings(pocURL: pocURL), live.hasAnyConnectionValue {
            return live
        }
        return profile.settings
    }

    /// By id, or by name (case- and space-insensitive, like Finder folder names).
    public static func find(_ query: String, in store: VaultProfilesStore) throws -> VaultProfile {
        if let exact = store.profiles.first(where: { $0.id == query }) { return exact }
        let key = VaultFinderName.folderKey(query)
        let hits = store.profiles.filter { VaultFinderName.folderKey($0.name) == key }
        if hits.count == 1 { return hits[0] }
        if hits.count > 1 { throw Failure.ambiguous(query) }
        throw Failure.notFound(query)
    }

    /// The vault to use when none is named: the chosen default, else vault #1, else the first.
    public static func defaultProfile(in store: VaultProfilesStore) -> VaultProfile? {
        store.profile(id: store.defaultVaultID) ?? store.legacyProfile ?? store.profiles.first
    }

    @discardableResult
    public static func add(name rawName: String?, settings: VaultSettings, to store: inout VaultProfilesStore, newID: String = UUID().uuidString) throws -> VaultProfile {
        let others = store.profiles.map(\.name)
        let name = rawName.map(VaultFinderName.normalize) ?? VaultFinderName.suggested(for: settings, others: others)
        if let problem = VaultFinderName.problem(name, others: others) {
            throw Failure.invalidName(problem.description)
        }
        var normalized = settings
        normalized.normalizeForSave()
        let profile = VaultProfile(id: newID, name: name, settings: normalized)
        store.profiles.append(profile)
        return profile
    }

    @discardableResult
    public static func remove(_ query: String, from store: inout VaultProfilesStore) throws -> VaultProfile {
        let p = try find(query, in: store)
        store.profiles.removeAll { $0.id == p.id }
        if store.defaultVaultID == p.id { store.defaultVaultID = nil }
        return p
    }

    public static func rename(_ query: String, to rawName: String, in store: inout VaultProfilesStore) throws {
        let p = try find(query, in: store)
        let name = VaultFinderName.normalize(rawName)
        let others = store.profiles.filter { $0.id != p.id }.map(\.name)
        if let problem = VaultFinderName.problem(name, others: others) {
            throw Failure.invalidName(problem.description)
        }
        if let i = store.profiles.firstIndex(where: { $0.id == p.id }) { store.profiles[i].name = name }
    }

    public static func use(_ query: String, in store: inout VaultProfilesStore) throws {
        store.defaultVaultID = try find(query, in: store).id
    }

    /// `CRYPTOMAKO_PASSWORD` + `_WORK_PHOTOS` for "Work Photos".
    public static func envName(_ base: String, for profile: VaultProfile) -> String {
        let suffix = VaultFinderName.normalize(profile.name).uppercased().unicodeScalars.map { scalar -> String in
            (scalar.isASCII && CharacterSet.alphanumerics.contains(scalar)) ? String(scalar) : "_"
        }.joined()
        return "\(base)_\(suffix)"
    }

    /// The per-vault variable when it is set, else the shared one.
    public static func envVar(_ base: String, for profile: VaultProfile, environment: [String: String] = ProcessInfo.processInfo.environment) -> String {
        let specific = envName(base, for: profile)
        if let v = environment[specific], !v.isEmpty { return specific }
        return base
    }
}
