import Foundation

// MARK: - Per-vault state locations

/// Where one vault keeps its Keychain items and app-group state files.
///
/// The vault migrated from a single-vault install (≤ 1.0.23) keeps the exact
/// legacy names (`vault-password`, `vault-lock-state.json`,
/// `backup-sync-state.json`, …), so upgrading moves nothing: its credentials,
/// lock gate, Finder-permission refresh state and backup index are the same
/// files and items 1.0.23 used. Every other vault gets `-<vaultID>` suffixed
/// files and `.<vaultID>` suffixed Keychain accounts.
public struct VaultStateFiles: Sendable, Equatable {
    /// nil = legacy (unsuffixed) names.
    public let suffix: String?
    /// Directory the JSON files live in (app-group container; tests pass a temp dir).
    public let directory: URL?

    public init(suffix: String?, directory: URL? = VaultStateFiles.appGroupDirectory) {
        self.suffix = suffix
        self.directory = directory
    }

    public static var appGroupDirectory: URL? {
        FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: AppIdentifiers.appGroup)
    }

    public static func legacy(directory: URL? = VaultStateFiles.appGroupDirectory) -> VaultStateFiles {
        VaultStateFiles(suffix: nil, directory: directory)
    }

    /// State for a registered File Provider domain that no vault profile claims.
    /// Never the legacy files, never another vault's files.
    public static func orphan(domainIdentifier: String, directory: URL? = VaultStateFiles.appGroupDirectory) -> VaultStateFiles {
        let safe = domainIdentifier.unicodeScalars.map { scalar -> String in
            CharacterSet.alphanumerics.contains(scalar) || scalar == "-" ? String(scalar) : "_"
        }.joined()
        return VaultStateFiles(suffix: "orphan-\(safe)", directory: directory)
    }

    public var isLegacy: Bool { suffix == nil }

    public func url(base: String) -> URL? {
        let name = suffix.map { "\(base)-\($0).json" } ?? "\(base).json"
        return directory?.appendingPathComponent(name)
    }

    /// App-group subfolder for Finder caches, excluded from Time Machine (1.2.10).
    public static let cacheDirectoryName = "finder-cache"

    public var cacheDirectory: URL? {
        directory?.appendingPathComponent(Self.cacheDirectoryName, isDirectory: true)
    }

    /// Where a Finder cache file lives: inside cacheDirectory (created on first use and
    /// excluded from Time Machine). A file still at the pre-1.2.10 top-level path is moved.
    public func cacheURL(base: String) -> URL? {
        guard let dir = cacheDirectory, let old = url(base: base) else { return nil }
        let new = dir.appendingPathComponent(old.lastPathComponent)
        let fm = FileManager.default
        if !fm.fileExists(atPath: dir.path) {
            try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
            BackupExclusion.exclude(dir)
        }
        if fm.fileExists(atPath: old.path) {
            if fm.fileExists(atPath: new.path) {
                try? fm.removeItem(at: old)
            } else {
                try? fm.moveItem(at: old, to: new)
            }
        }
        return new
    }

    public var lockState: URL? { url(base: "vault-lock-state") }
    public var capabilityRefresh: URL? { cacheURL(base: "capability-refresh-v2") }
    public var capabilityItems: URL? { cacheURL(base: "capability-refresh-items") }
    public var backupSyncState: URL? { url(base: "backup-sync-state") }
    /// What the File Provider last reported per folder (remote change polling).
    public var remoteChanges: URL? { cacheURL(base: "fileprovider-remote-changes") }

    /// Pre-1.2.10 top-level paths of the Finder caches (wiped too, in case a copy remains).
    public var legacyFinderCacheFiles: [URL] {
        ["capability-refresh-v2", "capability-refresh-items", "fileprovider-remote-changes"].compactMap { url(base: $0) }
    }

    public var secretKeyAccount: String {
        suffix.map { "\(AppIdentifiers.secretKeyAccount).\($0)" } ?? AppIdentifiers.secretKeyAccount
    }

    public var passwordAccount: String {
        suffix.map { "\(AppIdentifiers.passwordAccount).\($0)" } ?? AppIdentifiers.passwordAccount
    }

    /// Every app-group file this vault owns (for removal of a vault).
    public var allFiles: [URL] {
        [lockState, capabilityRefresh, capabilityItems, backupSyncState, remoteChanges].compactMap { $0 }
    }

    /// Per-domain caches that describe what Finder had (cleartext names of materialized
    /// items, capability-refresh progress). Cleared when "Remove from Mac when locked"
    /// removes the domain; lock state and Backup bookkeeping are kept.
    public var finderCacheFiles: [URL] {
        [capabilityRefresh, capabilityItems, remoteChanges].compactMap { $0 }
    }
}

// MARK: - Profile

/// One remote vault the app knows about. Non-secret; secrets live in the Keychain
/// under `stateFiles.secretKeyAccount` / `passwordAccount`.
public struct VaultProfile: Codable, Equatable, Identifiable, Sendable {
    public var id: String
    /// Vault name (CryptoMako window, menu bar, CLI). Unique; see `VaultFinderName`.
    public var name: String
    /// Optional "Name in Finder" (File Provider domain displayName). nil = the
    /// default, the vault name (1.2.12; before, "CryptoMako - <name>") (`VaultFinderName.defaultFinderName`). vaults.json
    /// key `finderName` (1.2.6); other platforms may ignore it.
    public var finderName: String?
    public var settings: VaultSettings
    /// `cryptomako.<jti>` once known (first unlock, or adopted from the domain
    /// 1.0.23 registered). The extension finds its vault by this.
    public var domainIdentifier: String?
    /// True only for the vault migrated from a single-vault install: it keeps the
    /// legacy Keychain names and state files and mirrors its settings into the
    /// legacy `settings.json` / `~/.config/cryptomako/poc.json` (CLI, Windows docs).
    public var usesLegacyStorage: Bool
    public var addedAt: Date
    /// "Remove from Mac when locked" (1.2.3, off by default): Lock removes this vault's
    /// Finder location, so macOS deletes the downloaded copies and the listing, instead of
    /// only disconnecting it. Unlock adds it back and it enumerates fresh.
    public var removeFromMacWhenLocked: Bool
    /// "Hide from Spotlight" (off by default): the domain is registered as
    /// "<Name in Finder>.noindex", so Spotlight skips its CloudStorage folder.
    /// See SpotlightHiding.
    public var hideFromSpotlight: Bool
    /// Keys written by other platforms that this version doesn't know; kept on save.
    public var unknownKeys: [String: JSONValue] = [:]

    public init(
        id: String = UUID().uuidString,
        name: String,
        settings: VaultSettings,
        domainIdentifier: String? = nil,
        usesLegacyStorage: Bool = false,
        addedAt: Date = Date(),
        removeFromMacWhenLocked: Bool = false,
        finderName: String? = nil,
        hideFromSpotlight: Bool = false
    ) {
        self.id = id
        self.name = name
        self.finderName = VaultFinderName.storedFinderName(finderName)
        self.settings = settings
        self.domainIdentifier = domainIdentifier
        self.usesLegacyStorage = usesLegacyStorage
        // Whole seconds: vaults.json stores ISO 8601, so in-memory == on-disk.
        self.addedAt = Date(timeIntervalSince1970: addedAt.timeIntervalSince1970.rounded(.down))
        self.removeFromMacWhenLocked = removeFromMacWhenLocked
        self.hideFromSpotlight = hideFromSpotlight
    }

    private enum CodingKeys: String, CodingKey {
        case id, name, finderName, settings, domainIdentifier, usesLegacyStorage, addedAt, removeFromMacWhenLocked, hideFromSpotlight
    }

    /// vaults.json written before 1.2.3 has no removeFromMacWhenLocked: it stays off.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        settings = try c.decode(VaultSettings.self, forKey: .settings)
        domainIdentifier = try c.decodeIfPresent(String.self, forKey: .domainIdentifier)
        // Optional in vaults.json (Linux/Windows may omit them): defaults apply.
        usesLegacyStorage = try c.decodeIfPresent(Bool.self, forKey: .usesLegacyStorage) ?? false
        addedAt = try c.decodeIfPresent(Date.self, forKey: .addedAt) ?? Date(timeIntervalSince1970: 0)
        removeFromMacWhenLocked = try c.decodeIfPresent(Bool.self, forKey: .removeFromMacWhenLocked) ?? false
        // Before this setting existed there is no hideFromSpotlight: it stays off.
        hideFromSpotlight = try c.decodeIfPresent(Bool.self, forKey: .hideFromSpotlight) ?? false
        // Before 1.2.6 there is no finderName: the default applies.
        finderName = VaultFinderName.storedFinderName(try c.decodeIfPresent(String.self, forKey: .finderName))
        unknownKeys = try UnknownJSONKeys.decode(
            from: decoder,
            known: ["id", "name", "finderName", "settings", "domainIdentifier", "usesLegacyStorage", "addedAt", "removeFromMacWhenLocked", "hideFromSpotlight"]
        )
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(id, forKey: .id)
        try c.encode(name, forKey: .name)
        try c.encodeIfPresent(finderName, forKey: .finderName)
        try c.encode(settings, forKey: .settings)
        try c.encodeIfPresent(domainIdentifier, forKey: .domainIdentifier)
        try c.encode(usesLegacyStorage, forKey: .usesLegacyStorage)
        try c.encode(addedAt, forKey: .addedAt)
        try c.encode(removeFromMacWhenLocked, forKey: .removeFromMacWhenLocked)
        // Written only when on, so vaults.json of vaults that don't use it is unchanged.
        if hideFromSpotlight {
            try c.encode(true, forKey: .hideFromSpotlight)
        }
        try UnknownJSONKeys.encode(unknownKeys, to: encoder)
    }

    /// What Finder shows: the custom "Name in Finder", or "CryptoMako - <name>".
    public var effectiveFinderName: String {
        finderName ?? VaultFinderName.defaultFinderName(forVaultName: name)
    }

    /// The File Provider domain displayName to register: the Finder name, plus
    /// ".noindex" while "Hide from Spotlight" is on.
    public var domainDisplayName: String {
        SpotlightHiding.domainDisplayName(finderName: effectiveFinderName, hidden: hideFromSpotlight)
    }

    public func stateFiles(directory: URL? = VaultStateFiles.appGroupDirectory) -> VaultStateFiles {
        usesLegacyStorage ? .legacy(directory: directory) : VaultStateFiles(suffix: id, directory: directory)
    }

    /// Short "bucket/prefix · host" line for cards and menus.
    public var locationSummary: String {
        if settings.isLocal { return settings.localVaultPath }
        let prefix = settings.normalizedPrefix
        let host = URL(string: settings.endpoint)?.host ?? settings.endpoint
        let bucket = settings.bucket.isEmpty ? "<bucket>" : settings.bucket
        return "\(bucket)/\(prefix) · \(host)"
    }
}

// MARK: - Store (vaults.json)

public struct VaultProfilesStore: Codable, Equatable, Sendable {
    public static let currentVersion = 1
    public static let fileName = "vaults.json"
    /// Display name the single 1.0.23 domain was registered with.
    public static let legacyDomainDisplayName = "CryptoMako"

    public var version: Int
    public var profiles: [VaultProfile]
    /// Vault the optional macFUSE sync volume (rclone) is attached to.
    public var syncVolumeVaultID: String?
    /// Vault the command-line tools use when none is named (`cryptomako vaults use`).
    public var defaultVaultID: String?
    /// Keys written by other platforms that this version doesn't know; kept on save.
    public var unknownKeys: [String: JSONValue] = [:]

    private enum CodingKeys: String, CodingKey {
        case version, profiles, syncVolumeVaultID, defaultVaultID
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        version = try c.decodeIfPresent(Int.self, forKey: .version) ?? Self.currentVersion
        profiles = try c.decodeIfPresent([VaultProfile].self, forKey: .profiles) ?? []
        syncVolumeVaultID = try c.decodeIfPresent(String.self, forKey: .syncVolumeVaultID)
        defaultVaultID = try c.decodeIfPresent(String.self, forKey: .defaultVaultID)
        unknownKeys = try UnknownJSONKeys.decode(from: decoder, known: ["version", "profiles", "syncVolumeVaultID", "defaultVaultID"])
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(version, forKey: .version)
        try c.encode(profiles, forKey: .profiles)
        try c.encodeIfPresent(syncVolumeVaultID, forKey: .syncVolumeVaultID)
        try c.encodeIfPresent(defaultVaultID, forKey: .defaultVaultID)
        try UnknownJSONKeys.encode(unknownKeys, to: encoder)
    }

    /// vaults.json exists but can't be decoded. Nothing is moved, rewritten or dropped.
    public struct UnreadableError: LocalizedError, Equatable {
        public let path: String
        public let reason: String
        public var errorDescription: String? {
            "Can't read the vault list \(path): \(reason). Nothing was changed. Fix the file (or move it away to start over) and try again."
        }
    }

    /// Decodes vaults.json, throwing UnreadableError with the reason when it can't.
    public static func read(from url: URL) throws -> VaultProfilesStore {
        let data: Data
        do { data = try Data(contentsOf: url) } catch {
            throw UnreadableError(path: url.path, reason: error.localizedDescription)
        }
        do { return try JSONDecoder.vaultProfiles.decode(VaultProfilesStore.self, from: data) } catch {
            throw UnreadableError(path: url.path, reason: describe(error))
        }
    }

    static func describe(_ error: Error) -> String {
        switch error as? DecodingError {
        case .dataCorrupted(let ctx): return "not valid JSON (\(ctx.debugDescription))"
        case .keyNotFound(let key, let ctx): return "missing \"\(key.stringValue)\" at \(pathText(ctx.codingPath))"
        case .typeMismatch(_, let ctx), .valueNotFound(_, let ctx):
            return "wrong value at \(pathText(ctx.codingPath)) (\(ctx.debugDescription))"
        default: return error.localizedDescription
        }
    }

    private static func pathText(_ path: [CodingKey]) -> String {
        path.isEmpty ? "top level" : path.map { $0.intValue.map { "[\($0)]" } ?? $0.stringValue }.joined(separator: ".")
    }

    public init(version: Int = VaultProfilesStore.currentVersion, profiles: [VaultProfile] = [], syncVolumeVaultID: String? = nil, defaultVaultID: String? = nil) {
        self.version = version
        self.profiles = profiles
        self.syncVolumeVaultID = syncVolumeVaultID
        self.defaultVaultID = defaultVaultID
    }

    public static var defaultURL: URL? {
        VaultStateFiles.appGroupDirectory?.appendingPathComponent(fileName)
    }

    // MARK: IO

    /// nil when the file is missing or unreadable (pre-migration).
    public static func load(from url: URL? = defaultURL) -> VaultProfilesStore? {
        guard let url, let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder.vaultProfiles.decode(VaultProfilesStore.self, from: data)
    }

    /// Atomic write, then read back and compare before reporting success.
    public func save(to url: URL? = defaultURL) throws {
        guard let url else { throw CocoaError(.fileNoSuchFile) }
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let data = try JSONEncoder.vaultProfiles.encode(self)
        try data.write(to: url, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        // Verify what is on disk decodes to exactly what we meant to write.
        let intended = try JSONDecoder.vaultProfiles.decode(VaultProfilesStore.self, from: data)
        guard let back = Self.load(from: url), back == intended else {
            throw CocoaError(.fileWriteUnknown)
        }
    }

    // MARK: Migration

    public enum MigrationOutcome: Equatable, Sendable {
        /// vaults.json already existed and decoded; nothing written.
        case alreadyMigrated
        /// Created vault #1 from the single-vault settings.
        case migratedLegacyVault
        /// No legacy settings either: fresh install with zero vaults.
        case freshInstall
    }

    /// Idempotent and crash-safe. Never deletes or rewrites any legacy file:
    /// the migrated vault #1 keeps using the legacy settings, Keychain items and
    /// state files in place, so a crash at any point leaves 1.0.23's files intact
    /// and the next launch simply redoes this step.
    public static func loadOrMigrate(
        storeURL: URL? = defaultURL,
        legacySettings: () -> VaultSettings? = { VaultSettings.load() },
        newID: () -> String = { UUID().uuidString },
        now: Date = Date()
    ) throws -> (store: VaultProfilesStore, outcome: MigrationOutcome) {
        guard let storeURL else { throw CocoaError(.fileNoSuchFile) }
        if FileManager.default.fileExists(atPath: storeURL.path) {
            // Unreadable (truncated / future format / hand-edited): report it and leave the file
            // exactly as it is. Never move it aside or start over, which would drop vaults.
            return (try read(from: storeURL), .alreadyMigrated)
        }
        guard let legacy = legacySettings(), legacy.hasAnyConnectionValue else {
            let empty = VaultProfilesStore()
            try empty.save(to: storeURL)
            return (empty, .freshInstall)
        }
        let first = VaultProfile(
            id: newID(),
            name: legacyDomainDisplayName,
            settings: legacy,
            domainIdentifier: nil,
            usesLegacyStorage: true,
            addedAt: now
        )
        let store = VaultProfilesStore(profiles: [first])
        try store.save(to: storeURL)
        return (store, .migratedLegacyVault)
    }

    // MARK: Lookup

    public func profile(id: String?) -> VaultProfile? {
        guard let id else { return nil }
        return profiles.first { $0.id == id }
    }

    public var legacyProfile: VaultProfile? {
        profiles.first { $0.usesLegacyStorage }
    }

    /// The vault a File Provider domain serves. The legacy vault also claims a
    /// domain before its identifier is recorded (1.0.23 registered it under
    /// `cryptomako.<jti>` before vaults.json existed). nil = orphan: fail closed.
    public func profile(forDomainIdentifier domainID: String) -> VaultProfile? {
        if let exact = profiles.first(where: { $0.domainIdentifier == domainID }) {
            return exact
        }
        if let legacy = legacyProfile, legacy.domainIdentifier == nil,
           domainID.hasPrefix("cryptomako.")
        {
            return legacy
        }
        return nil
    }

    /// State files for a domain: its vault's, or an isolated orphan set.
    public func stateFiles(forDomainIdentifier domainID: String, directory: URL? = VaultStateFiles.appGroupDirectory) -> VaultStateFiles {
        if let p = profile(forDomainIdentifier: domainID) {
            return p.stateFiles(directory: directory)
        }
        return .orphan(domainIdentifier: domainID, directory: directory)
    }

    /// Extension-side resolution. Without vaults.json (app not yet launched after
    /// the upgrade) the only possible vault is the single 1.0.23 one: legacy files.
    public static func stateFiles(
        forDomainIdentifier domainID: String,
        storeURL: URL? = defaultURL,
        directory: URL? = VaultStateFiles.appGroupDirectory
    ) -> VaultStateFiles {
        guard let store = load(from: storeURL) else { return .legacy(directory: directory) }
        return store.stateFiles(forDomainIdentifier: domainID, directory: directory)
    }

    /// Adopt the domain 1.0.23 registered for the migrated vault, so it keeps the
    /// same identifier (same CloudStorage folder, downloads, pending uploads).
    /// Only when exactly one unclaimed `cryptomako.*` domain exists.
    @discardableResult
    public mutating func adoptLegacyDomain(registeredDomainIDs: [String]) -> Bool {
        guard let idx = profiles.firstIndex(where: { $0.usesLegacyStorage && $0.domainIdentifier == nil }) else {
            return false
        }
        let claimed = Set(profiles.compactMap(\.domainIdentifier))
        let candidates = registeredDomainIDs.filter { $0.hasPrefix("cryptomako.") && !claimed.contains($0) }
        guard candidates.count == 1, let id = candidates.first else { return false }
        profiles[idx].domainIdentifier = id
        return true
    }

    /// Which vault owns `domainID` other than `exceptVaultID` (duplicate-vault guard).
    public func owner(ofDomainIdentifier domainID: String, except exceptVaultID: String) -> VaultProfile? {
        profiles.first { $0.id != exceptVaultID && $0.domainIdentifier == domainID }
    }
}

extension VaultSettings {
    /// True when a legacy file holds something worth migrating (not an all-default struct).
    public var hasAnyConnectionValue: Bool {
        !endpoint.isEmpty || !bucket.isEmpty || !accessKey.isEmpty || !localVaultPath.isEmpty || !prefix.isEmpty
    }
}

extension JSONEncoder {
    static var vaultProfiles: JSONEncoder {
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        e.dateEncodingStrategy = .iso8601
        return e
    }
}

extension JSONDecoder {
    static var vaultProfiles: JSONDecoder {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .iso8601
        return d
    }
}

// MARK: - Finder name rules

/// Rules for the Finder name (File Provider domain displayName). macOS shows it in
/// the sidebar and names the folder `~/Library/CloudStorage/CryptoMako-<name>`
/// with spaces removed (checked with the CMProbe provider: "CMProbe Two" →
/// `CMProbe-CMProbeTwo`), so uniqueness compares that folder form.
public enum VaultFinderName {
    public static let maxLength = 40

    public enum Problem: Equatable, Sendable, CustomStringConvertible {
        case empty
        case tooLong
        case leadingDot
        case disallowedCharacter(Character)
        case duplicate(String)
        case tooLongFinderName(Int)

        public var description: String {
            switch self {
            case .empty: return "Enter a name."
            case .tooLong: return "Use at most \(VaultFinderName.maxLength) characters."
            case .leadingDot: return "The name can't start with a dot."
            case .disallowedCharacter(let c):
                let shown = c.unicodeScalars.allSatisfy { CharacterSet.controlCharacters.contains($0) } ? "a control character" : "“\(c)”"
                return "The name can't contain \(shown). Use letters, numbers, spaces, - _ . ( )."
            case .duplicate(let other): return "“\(other)” already uses this name."
            case .tooLongFinderName(let n): return "Use at most \(n) characters."
            }
        }
    }

    /// Trim surrounding whitespace and NFC-normalize.
    public static func normalize(_ raw: String) -> String {
        raw.trimmingCharacters(in: .whitespacesAndNewlines).precomposedStringWithCanonicalMapping
    }

    /// Folder-form key: spaces removed, case-insensitive (APFS default).
    public static func folderKey(_ name: String) -> String {
        normalize(name).replacingOccurrences(of: " ", with: "").lowercased()
    }

    public static func isAllowed(_ c: Character) -> Bool {
        if c == " " || c == "-" || c == "_" || c == "." || c == "(" || c == ")" { return true }
        return c.unicodeScalars.allSatisfy { CharacterSet.alphanumerics.contains($0) }
            && !c.unicodeScalars.contains { CharacterSet.controlCharacters.contains($0) }
    }

    /// nil = valid. `others` are the names of every *other* vault.
    public static func problem(_ raw: String, others: [String]) -> Problem? {
        let name = normalize(raw)
        if name.isEmpty || name.replacingOccurrences(of: ".", with: "").isEmpty { return .empty }
        if name.count > maxLength { return .tooLong }
        if name.hasPrefix(".") { return .leadingDot }
        if let bad = name.first(where: { !isAllowed($0) }) { return .disallowedCharacter(bad) }
        let key = folderKey(name)
        if let clash = others.first(where: { folderKey($0) == key }) { return .duplicate(clash) }
        return nil
    }

    // MARK: Name in Finder (1.2.6)

    /// Prefix of the default Finder name.
    public static let finderNamePrefix = "CryptoMako - "
    /// "CryptoMako - " plus a 40-character vault name, with room to spare.
    public static let finderNameMaxLength = 60

    /// Removes leading "CryptoMako - " (or "CryptoMako-", any case, repeated).
    /// Since 1.2.12 the domain displayName is registered WITHOUT this prefix,
    /// because macOS puts the app name in front of it in the Finder sidebar
    /// ("CryptoMako - CryptoMako - vault" was shown before).
    public static func strippingAppPrefix(_ raw: String) -> String {
        var n = normalize(raw)
        while true {
            let lower = n.lowercased()
            if lower.hasPrefix("cryptomako - ") {
                n = normalize(String(n.dropFirst("cryptomako - ".count)))
            } else if lower.hasPrefix("cryptomako-") {
                n = normalize(String(n.dropFirst("cryptomako-".count)))
            } else {
                return n
            }
        }
    }

    /// Default domain displayName (1.2.12): the vault name without a leading
    /// "CryptoMako - ". A vault named "CryptoMako" (the migrated single vault) or
    /// an empty name gives "Vault", so Finder shows "CryptoMako - Vault" and never
    /// a bare "CryptoMako".
    public static func defaultFinderName(forVaultName vaultName: String) -> String {
        let n = strippingAppPrefix(vaultName)
        if n.isEmpty || isBareAppName(n) {
            return "Vault"
        }
        return n
    }

    /// Stored form of a custom Finder name: nil when empty or a bare "CryptoMako"
    /// (= use the default, the vault name). A leading "CryptoMako - " is dropped
    /// (1.2.12), so older custom names stop doubling the prefix in Finder.
    public static func storedFinderName(_ raw: String?) -> String? {
        guard let raw else { return nil }
        let n = strippingAppPrefix(raw)
        if n.isEmpty || isBareAppName(n) { return nil }
        return n
    }

    /// "CryptoMako" alone says nothing about which vault it is (1.2.10).
    public static func isBareAppName(_ name: String) -> Bool {
        folderKey(normalize(name)) == folderKey(VaultProfilesStore.legacyDomainDisplayName)
    }

    /// The domain displayName: the custom one unless empty or bare, else the default.
    /// Never empty and never a bare "CryptoMako".
    public static func effectiveFinderName(custom: String?, vaultName: String) -> String {
        storedFinderName(custom) ?? defaultFinderName(forVaultName: vaultName)
    }

    /// What the Finder sidebar shows for a domain displayName: macOS puts the
    /// app name in front of it.
    public static func sidebarName(forDisplayName displayName: String) -> String {
        finderNamePrefix + displayName
    }

    /// nil = valid. Empty is valid (= the default). `others` are the effective
    /// Finder names of every other vault (two locations can't share a folder).
    public static func finderNameProblem(_ raw: String, others: [String]) -> Problem? {
        let name = normalize(raw)
        if name.isEmpty { return nil }
        if name.replacingOccurrences(of: ".", with: "").isEmpty { return .empty }
        if name.count > finderNameMaxLength { return .tooLongFinderName(finderNameMaxLength) }
        if name.hasPrefix(".") { return .leadingDot }
        if let bad = name.first(where: { !isAllowed($0) }) { return .disallowedCharacter(bad) }
        let key = folderKey(name)
        if let clash = others.first(where: { folderKey($0) == key }) { return .duplicate(clash) }
        return nil
    }

    /// The ~/Library/CloudStorage folder macOS uses for a Finder name.
    public static func cloudStorageFolderName(_ finderName: String) -> String {
        "CryptoMako-" + normalize(finderName).replacingOccurrences(of: " ", with: "")
    }

    /// Default from the bucket (plus the last prefix folder), made valid and unique.
    public static func suggested(for settings: VaultSettings, others: [String]) -> String {
        var base: String
        if settings.isLocal {
            base = URL(fileURLWithPath: settings.localVaultPath).lastPathComponent
        } else {
            base = settings.bucket
            let last = settings.normalizedPrefix.split(separator: "/").last.map(String.init) ?? ""
            if !last.isEmpty { base += base.isEmpty ? last : "-\(last)" }
        }
        base = String(normalize(base).map { isAllowed($0) ? $0 : "-" })
        while base.hasPrefix(".") { base.removeFirst() }
        base = String(base.prefix(maxLength)).trimmingCharacters(in: .whitespaces)
        if base.isEmpty { base = "Vault" }
        return uniquified(base, others: others)
    }

    /// `name`, or `name 2`, `name 3`… until the folder form is unique.
    public static func uniquified(_ name: String, others: [String]) -> String {
        let keys = Set(others.map(folderKey))
        if !keys.contains(folderKey(name)) { return name }
        var n = 2
        while true {
            let suffix = " \(n)"
            let candidate = String(name.prefix(maxLength - suffix.count)) + suffix
            if !keys.contains(folderKey(candidate)) { return candidate }
            n += 1
        }
    }
}

// MARK: - Backup destinations

public enum BackupDestinations {
    /// Where a source's backup goes.
    public enum Resolution: Equatable, Sendable {
        /// This vault (its own pick, or vault #1 for sources from 1.0.23 that have none).
        case vault(String)
        /// It picked a vault that was removed: no backup until another is chosen.
        /// (Before 1.2.0 it silently fell back to vault #1, sending data elsewhere.)
        case missing(String)
        /// No vaults configured.
        case noVaults
    }

    public static func resolve(_ source: BackupSource, store: VaultProfilesStore) -> Resolution {
        if let picked = source.destinationVaultID {
            if let chosen = store.profile(id: picked) { return .vault(chosen.id) }
            return .missing(picked)
        }
        if let first = (store.legacyProfile ?? store.profiles.first)?.id { return .vault(first) }
        return .noVaults
    }

    /// Destination vault ID, or nil when it is missing / there are no vaults.
    public static func effectiveVaultID(for source: BackupSource, store: VaultProfilesStore) -> String? {
        if case .vault(let id) = resolve(source, store: store) { return id }
        return nil
    }

    /// Sources whose destination vault no longer exists (shown as a warning; never run).
    public static func missingDestination(_ sources: [BackupSource], store: VaultProfilesStore) -> [BackupSource] {
        sources.filter { if case .missing = resolve($0, store: store) { return true } else { return false } }
    }

    /// Sources grouped by destination vault, in vault order, preserving source order.
    public static func grouped(_ sources: [BackupSource], store: VaultProfilesStore) -> [(vaultID: String, sources: [BackupSource])] {
        var byVault: [String: [BackupSource]] = [:]
        for s in sources {
            guard let v = effectiveVaultID(for: s, store: store) else { continue }
            byVault[v, default: []].append(s)
        }
        return store.profiles.compactMap { p in
            byVault[p.id].map { (p.id, $0) }
        }
    }
}
