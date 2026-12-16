import CryptoMakoShared
import Foundation
import XCTest

/// 1.0.24 multi-vault: migration from the single-vault (1.0.23) layout, Finder
/// name rules, the per-vault lock gate, per-vault state files and backup keying.
final class MultiVaultTests: XCTestCase {
    private var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory
            .appendingPathComponent("cm-multivault-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
    }

    private var storeURL: URL { dir.appendingPathComponent("vaults.json") }

    private func legacySettings() -> VaultSettings {
        VaultSettings(
            storageMode: .s3,
            endpoint: "https://minio.example.net:9000",
            region: "us-east-1",
            bucket: "backupsfotosfamilia",
            prefix: "vault/",
            accessKey: "AKEXAMPLE",
            autoReconnect: true
        )
    }

    /// Lays down the app-group files a 1.0.23 install has, returns their bytes.
    @discardableResult
    private func writeLegacyFiles() throws -> [String: Data] {
        var out: [String: Data] = [:]
        let lock = try JSONEncoder().encode(VaultLockState.lockedNow())
        out["vault-lock-state.json"] = lock
        out["capability-refresh-v2.json"] = Data(#"{"requestedGeneration":7,"completedGeneration":7}"#.utf8)
        out["capability-refresh-items.json"] = try JSONEncoder().encode(AppMaterializedList(entries: []))
        var state = BackupSyncState()
        state.files[BackupSyncState.key(vaultFolder: "Fotos", relativePath: "2022/a.CR2")] =
            BackupFileFingerprint(size: 42, contentModification: Date(timeIntervalSinceReferenceDate: 1000))
        out["backup-sync-state.json"] = try JSONEncoder().encode(state)
        out["settings.json"] = try JSONEncoder().encode(legacySettings())
        out["backup-sources.json"] = try JSONEncoder().encode(
            BackupSourcesStore(sources: [BackupSource(id: "src-1", path: "/Users/x/Fotos", vaultFolderName: "Fotos")])
        )
        for (name, data) in out {
            try data.write(to: dir.appendingPathComponent(name))
        }
        return out
    }

    private func assertLegacyFilesUnchanged(_ before: [String: Data], file: StaticString = #filePath, line: UInt = #line) throws {
        for (name, data) in before {
            // 1.2.10 moves Finder caches into finder-cache/ (Time Machine excluded), unchanged.
            var url = dir.appendingPathComponent(name)
            if !FileManager.default.fileExists(atPath: url.path) {
                url = dir.appendingPathComponent(VaultStateFiles.cacheDirectoryName).appendingPathComponent(name)
            }
            let now = try Data(contentsOf: url)
            XCTAssertEqual(now, data, "\(name) must not be rewritten by migration", file: file, line: line)
        }
    }

    // MARK: - Migration

    func testMigrationTurnsSingleVaultIntoVaultOneWithLegacyNames() throws {
        let before = try writeLegacyFiles()
        let (store, outcome) = try VaultProfilesStore.loadOrMigrate(
            storeURL: storeURL, legacySettings: { self.legacySettings() }, newID: { "v1" }
        )
        XCTAssertEqual(outcome, .migratedLegacyVault)
        XCTAssertEqual(store.profiles.count, 1)
        let v1 = try XCTUnwrap(store.profiles.first)
        XCTAssertEqual(v1.name, "CryptoMako", "same Finder name as 1.0.23")
        XCTAssertTrue(v1.usesLegacyStorage)
        XCTAssertNil(v1.domainIdentifier, "adopted from the registered domain, not invented")
        XCTAssertEqual(v1.settings, legacySettings(), "same connection settings")

        // Same Keychain items: no re-entering the password or the S3 secret.
        let files = v1.stateFiles(directory: dir)
        XCTAssertEqual(files.passwordAccount, "vault-password")
        XCTAssertEqual(files.secretKeyAccount, "s3-secret-key")
        XCTAssertEqual(files.passwordAccount, AppIdentifiers.passwordAccount)
        XCTAssertEqual(files.secretKeyAccount, AppIdentifiers.secretKeyAccount)
        // Same app-group files: lock gate, Finder-permission refresh, backup index.
        XCTAssertEqual(files.lockState?.lastPathComponent, "vault-lock-state.json")
        XCTAssertEqual(files.capabilityRefresh?.lastPathComponent, "capability-refresh-v2.json")
        XCTAssertEqual(files.capabilityItems?.lastPathComponent, "capability-refresh-items.json")
        XCTAssertEqual(files.backupSyncState?.lastPathComponent, "backup-sync-state.json")
        XCTAssertEqual(files.lockState?.deletingLastPathComponent().standardizedFileURL, dir.standardizedFileURL)
        try assertLegacyFilesUnchanged(before)
    }

    func testMigrationIsIdempotent() throws {
        let before = try writeLegacyFiles()
        let first = try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { self.legacySettings() }, newID: { "v1" })
        let second = try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { self.legacySettings() }, newID: { "OTHER" })
        XCTAssertEqual(second.outcome, .alreadyMigrated)
        XCTAssertEqual(second.store, first.store, "a second launch changes nothing")
        XCTAssertEqual(second.store.profiles.first?.id, "v1")
        try assertLegacyFilesUnchanged(before)
    }

    func testMigrationKeepsLaterEditsOnRelaunch() throws {
        try writeLegacyFiles()
        var (store, _) = try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { self.legacySettings() }, newID: { "v1" })
        store.profiles.append(VaultProfile(id: "v2", name: "Work", settings: legacySettings()))
        try store.save(to: storeURL)
        let again = try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { self.legacySettings() })
        XCTAssertEqual(again.outcome, .alreadyMigrated)
        XCTAssertEqual(again.store.profiles.map(\.id), ["v1", "v2"])
    }

    func testCrashBeforeStoreWrittenSimplyRedoesMigration() throws {
        // A crash before vaults.json exists leaves only 1.0.23 files: next launch migrates.
        let before = try writeLegacyFiles()
        XCTAssertFalse(FileManager.default.fileExists(atPath: storeURL.path))
        let (store, outcome) = try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { self.legacySettings() })
        XCTAssertEqual(outcome, .migratedLegacyVault)
        XCTAssertEqual(store.profiles.count, 1)
        try assertLegacyFilesUnchanged(before)
    }

    func testUnreadableStoreIsReportedAndLeftAlone() throws {
        let before = try writeLegacyFiles()
        let broken = Data(#"{"version":1,"profiles":[{"id":"#.utf8)
        try broken.write(to: storeURL)
        XCTAssertThrowsError(try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { self.legacySettings() }, newID: { "v1" })) { error in
            let e = error as? VaultProfilesStore.UnreadableError
            XCTAssertNotNil(e)
            XCTAssertTrue(e?.errorDescription?.contains("Can't read the vault list") == true)
            XCTAssertTrue(e?.errorDescription?.contains("not valid JSON") == true, e?.errorDescription ?? "")
        }
        XCTAssertEqual(try Data(contentsOf: storeURL), broken, "unreadable file never rewritten")
        let aside = try FileManager.default.contentsOfDirectory(atPath: dir.path).filter { $0.hasPrefix("vaults.json.unreadable-") }
        XCTAssertEqual(aside, [], "never moved aside")
        try assertLegacyFilesUnchanged(before)
    }

    func testWrongValueNamesTheField() throws {
        try Data(#"{"version":1,"profiles":[{"id":"a","name":"A","settings":{"bucket":5}}]}"#.utf8).write(to: storeURL)
        XCTAssertThrowsError(try VaultProfilesStore.read(from: storeURL)) { error in
            let text = (error as? LocalizedError)?.errorDescription ?? ""
            XCTAssertTrue(text.contains("bucket"), text)
        }
    }

    func testFreshInstallHasNoVaults() throws {
        let (store, outcome) = try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { nil })
        XCTAssertEqual(outcome, .freshInstall)
        XCTAssertTrue(store.profiles.isEmpty)
        let blank = try VaultProfilesStore.loadOrMigrate(storeURL: dir.appendingPathComponent("b.json"), legacySettings: { VaultSettings() })
        XCTAssertEqual(blank.outcome, .freshInstall, "an all-default legacy struct is not a vault")
    }

    func testStoreSaveVerifiesAndNormalizesPrefix() throws {
        var s = legacySettings()
        s.prefix = "no-trailing-slash"
        let store = VaultProfilesStore(profiles: [VaultProfile(id: "a", name: "A", settings: s)])
        XCTAssertNoThrow(try store.save(to: storeURL))
        XCTAssertEqual(VaultProfilesStore.load(from: storeURL)?.profiles.first?.settings.prefix, "no-trailing-slash/")
    }

    // MARK: - Finder domain: same identifier, no re-mount

    func testLegacyVaultAdoptsTheExistingDomain() throws {
        var store = VaultProfilesStore(profiles: [
            VaultProfile(id: "v1", name: "CryptoMako", settings: legacySettings(), usesLegacyStorage: true),
        ])
        XCTAssertTrue(store.adoptLegacyDomain(registeredDomainIDs: ["cryptomako.jti-123", "net.other.domain"]))
        XCTAssertEqual(store.profiles[0].domainIdentifier, "cryptomako.jti-123", "keeps 1.0.23's identifier")
        XCTAssertFalse(store.adoptLegacyDomain(registeredDomainIDs: ["cryptomako.jti-999"]), "never re-adopts")
        XCTAssertEqual(store.profiles[0].domainIdentifier, "cryptomako.jti-123")
    }

    func testAdoptionNeedsExactlyOneUnclaimedDomain() {
        var two = VaultProfilesStore(profiles: [
            VaultProfile(id: "v1", name: "CryptoMako", settings: legacySettings(), usesLegacyStorage: true),
        ])
        XCTAssertFalse(two.adoptLegacyDomain(registeredDomainIDs: ["cryptomako.a", "cryptomako.b"]))
        XCTAssertNil(two.profiles[0].domainIdentifier)
        var claimed = VaultProfilesStore(profiles: [
            VaultProfile(id: "v1", name: "CryptoMako", settings: legacySettings(), usesLegacyStorage: true),
            VaultProfile(id: "v2", name: "Work", settings: legacySettings(), domainIdentifier: "cryptomako.b"),
        ])
        XCTAssertTrue(claimed.adoptLegacyDomain(registeredDomainIDs: ["cryptomako.a", "cryptomako.b"]))
        XCTAssertEqual(claimed.profiles[0].domainIdentifier, "cryptomako.a")
    }

    func testExtensionResolvesItsVaultByDomainIdentifier() throws {
        let store = VaultProfilesStore(profiles: [
            VaultProfile(id: "v1", name: "CryptoMako", settings: legacySettings(), domainIdentifier: "cryptomako.one", usesLegacyStorage: true),
            VaultProfile(id: "v2", name: "Work", settings: legacySettings(), domainIdentifier: "cryptomako.two"),
        ])
        XCTAssertEqual(store.profile(forDomainIdentifier: "cryptomako.one")?.id, "v1")
        XCTAssertEqual(store.profile(forDomainIdentifier: "cryptomako.two")?.id, "v2")
        XCTAssertNil(store.profile(forDomainIdentifier: "cryptomako.three"), "orphan domain: fail closed")
        let one = store.stateFiles(forDomainIdentifier: "cryptomako.one", directory: dir)
        let two = store.stateFiles(forDomainIdentifier: "cryptomako.two", directory: dir)
        let orphan = store.stateFiles(forDomainIdentifier: "cryptomako.three", directory: dir)
        XCTAssertTrue(one.isLegacy)
        XCTAssertEqual(two.lockState?.lastPathComponent, "vault-lock-state-v2.json")
        XCTAssertEqual(two.passwordAccount, "vault-password.v2")
        XCTAssertEqual(two.secretKeyAccount, "s3-secret-key.v2")
        let all = [one, two, orphan].map { $0.lockState }
        XCTAssertEqual(Set(all).count, 3, "every domain has its own lock file")
        XCTAssertEqual(Set([one, two, orphan].map(\.backupSyncState)).count, 3)
    }

    func testUnadoptedLegacyVaultStillServesItsOldDomain() throws {
        // Between the upgrade and the first unlock, vault #1 has no recorded id yet.
        let store = VaultProfilesStore(profiles: [
            VaultProfile(id: "v1", name: "CryptoMako", settings: legacySettings(), usesLegacyStorage: true),
            VaultProfile(id: "v2", name: "Work", settings: legacySettings(), domainIdentifier: "cryptomako.two"),
        ])
        XCTAssertEqual(store.profile(forDomainIdentifier: "cryptomako.old")?.id, "v1")
        XCTAssertEqual(store.profile(forDomainIdentifier: "cryptomako.two")?.id, "v2")
        XCTAssertNil(store.profile(forDomainIdentifier: "net.example.other"))
    }

    func testExtensionWithoutStoreUsesLegacyFiles() {
        let files = VaultProfilesStore.stateFiles(
            forDomainIdentifier: "cryptomako.x",
            storeURL: dir.appendingPathComponent("missing.json"),
            directory: dir
        )
        XCTAssertTrue(files.isLegacy, "app not yet launched after upgrade: 1.0.23 behaviour")
    }

    func testDuplicateVaultGuard() {
        let store = VaultProfilesStore(profiles: [
            VaultProfile(id: "v1", name: "A", settings: legacySettings(), domainIdentifier: "cryptomako.same"),
            VaultProfile(id: "v2", name: "B", settings: legacySettings()),
        ])
        XCTAssertEqual(store.owner(ofDomainIdentifier: "cryptomako.same", except: "v2")?.id, "v1")
        XCTAssertNil(store.owner(ofDomainIdentifier: "cryptomako.same", except: "v1"))
    }

    // MARK: - Per-vault lock gate

    func testLockGateIsPerVault() throws {
        let a = VaultStateFiles(suffix: "a", directory: dir)
        let b = VaultStateFiles(suffix: "b", directory: dir)
        let legacy = VaultStateFiles.legacy(directory: dir)
        let stateA = try XCTUnwrap(VaultLockState.markUnlocked(at: a.lockState))
        XCTAssertTrue(VaultLockState.markLocked(at: b.lockState))
        XCTAssertTrue(VaultLockState.extensionMayServe(VaultLockState.load(from: a.lockState)))
        XCTAssertFalse(VaultLockState.extensionMayServe(VaultLockState.load(from: b.lockState)))
        XCTAssertFalse(VaultLockState.extensionMayServe(VaultLockState.load(from: legacy.lockState)), "missing = locked")
        // A token minted for A never validates a session cached for B.
        XCTAssertTrue(VaultLockState.cachedSessionValid(cachedToken: stateA.token, current: VaultLockState.load(from: a.lockState)))
        XCTAssertFalse(VaultLockState.cachedSessionValid(cachedToken: stateA.token, current: VaultLockState.load(from: b.lockState)))
        // Locking A leaves B's state alone, unlocking B leaves A alone.
        XCTAssertTrue(VaultLockState.markLocked(at: a.lockState))
        _ = VaultLockState.markUnlocked(at: b.lockState)
        XCTAssertFalse(VaultLockState.extensionMayServe(VaultLockState.load(from: a.lockState)))
        XCTAssertTrue(VaultLockState.extensionMayServe(VaultLockState.load(from: b.lockState)))
    }

    func testOrphanDomainStateNeverSharesLegacyFiles() {
        let orphan = VaultStateFiles.orphan(domainIdentifier: "cryptomako.x/../y", directory: dir)
        XCTAssertFalse(orphan.isLegacy)
        XCTAssertNotEqual(orphan.lockState, VaultStateFiles.legacy(directory: dir).lockState)
        XCTAssertFalse(orphan.lockState?.lastPathComponent.contains("/") ?? true)
        XCTAssertEqual(orphan.lockState?.deletingLastPathComponent().standardizedFileURL, dir.standardizedFileURL)
    }

    // MARK: - Backup state keyed per vault

    func testLegacyBackupIndexBelongsToVaultOne() throws {
        try writeLegacyFiles()
        let (store, _) = try VaultProfilesStore.loadOrMigrate(storeURL: storeURL, legacySettings: { self.legacySettings() }, newID: { "v1" })
        let v1 = try XCTUnwrap(store.legacyProfile).stateFiles(directory: dir)
        let state = try BackupSyncState.load(from: try XCTUnwrap(v1.backupSyncState))
        let key = BackupSyncState.key(vaultFolder: "Fotos", relativePath: "2022/a.CR2")
        XCTAssertTrue(
            state.files[key]?.matches(size: 42, contentModification: Date(timeIntervalSinceReferenceDate: 1000)) == true,
            "already-backed-up files stay skipped: no re-upload after the upgrade"
        )
    }

    func testBackupIndexesAreSeparatePerVault() throws {
        let v1 = VaultStateFiles.legacy(directory: dir)
        let v2 = VaultStateFiles(suffix: "v2", directory: dir)
        var s1 = BackupSyncState()
        s1.files["Fotos/a"] = BackupFileFingerprint(size: 1, contentModification: Date(timeIntervalSinceReferenceDate: 1))
        try s1.save(to: try XCTUnwrap(v1.backupSyncState))
        var s2 = BackupSyncState()
        s2.files["Fotos/a"] = BackupFileFingerprint(size: 2, contentModification: Date(timeIntervalSinceReferenceDate: 2))
        try s2.save(to: try XCTUnwrap(v2.backupSyncState))
        XCTAssertEqual(try BackupSyncState.load(from: v1.backupSyncState!).files["Fotos/a"]?.size, 1)
        XCTAssertEqual(try BackupSyncState.load(from: v2.backupSyncState!).files["Fotos/a"]?.size, 2,
                       "same folder name in another vault does not inherit vault #1's skips")
        XCTAssertTrue(try BackupSyncState.load(from: VaultStateFiles(suffix: "v3", directory: dir).backupSyncState!).files.isEmpty)
    }

    func testBackupSourcesFrom1023GoToVaultOne() throws {
        let json = #"{"sources":[{"id":"s1","path":"/p","vaultFolderName":"P","addedAt":0,"kind":"folder"}]}"#
        let old = try JSONDecoder().decode(BackupSourcesStore.self, from: Data(json.utf8))
        XCTAssertNil(old.sources[0].destinationVaultID)
        let store = VaultProfilesStore(profiles: [
            VaultProfile(id: "work", name: "Work", settings: legacySettings()),
            VaultProfile(id: "v1", name: "CryptoMako", settings: legacySettings(), usesLegacyStorage: true),
        ])
        XCTAssertEqual(BackupDestinations.effectiveVaultID(for: old.sources[0], store: store), "v1")
        var picked = old.sources[0]
        picked.destinationVaultID = "work"
        XCTAssertEqual(BackupDestinations.effectiveVaultID(for: picked, store: store), "work")
        picked.destinationVaultID = "deleted"
        XCTAssertNil(BackupDestinations.effectiveVaultID(for: picked, store: store), "removed vault: no silent fallback")
        XCTAssertEqual(BackupDestinations.resolve(picked, store: store), .missing("deleted"))
        XCTAssertEqual(BackupDestinations.missingDestination([picked, old.sources[0]], store: store).map(\.id), [picked.id])
        XCTAssertEqual(BackupDestinations.resolve(old.sources[0], store: VaultProfilesStore()), .noVaults)
        let data = try JSONEncoder().encode(BackupSourcesStore(sources: [picked]))
        XCTAssertEqual(try JSONDecoder().decode(BackupSourcesStore.self, from: data).sources[0].destinationVaultID, "deleted")
    }

    func testBackupGroupsByDestinationInVaultOrder() {
        let store = VaultProfilesStore(profiles: [
            VaultProfile(id: "v1", name: "CryptoMako", settings: legacySettings(), usesLegacyStorage: true),
            VaultProfile(id: "v2", name: "Work", settings: legacySettings()),
        ])
        let a = BackupSource(id: "a", path: "/a", vaultFolderName: "A", destinationVaultID: "v2")
        let b = BackupSource(id: "b", path: "/b", vaultFolderName: "B")
        let c = BackupSource(id: "c", path: "/c", vaultFolderName: "C", destinationVaultID: "v2")
        let groups = BackupDestinations.grouped([a, b, c], store: store)
        XCTAssertEqual(groups.map(\.vaultID), ["v1", "v2"])
        XCTAssertEqual(groups[0].sources.map(\.id), ["b"])
        XCTAssertEqual(groups[1].sources.map(\.id), ["a", "c"])
        XCTAssertTrue(BackupDestinations.grouped([a], store: VaultProfilesStore()).isEmpty)
    }

    // MARK: - Finder name rules

    func testFinderNameRules() {
        XCTAssertNil(VaultFinderName.problem("CryptoMako", others: []))
        XCTAssertNil(VaultFinderName.problem("Fotos familia (2024)", others: []))
        XCTAssertNil(VaultFinderName.problem("trabajo_v2.1-final", others: []))
        XCTAssertNil(VaultFinderName.problem("Café", others: []))
        XCTAssertEqual(VaultFinderName.problem("", others: []), .empty)
        XCTAssertEqual(VaultFinderName.problem("   ", others: []), .empty)
        XCTAssertEqual(VaultFinderName.problem("..", others: []), .empty)
        XCTAssertEqual(VaultFinderName.problem(".hidden", others: []), .leadingDot)
        XCTAssertEqual(VaultFinderName.problem(String(repeating: "a", count: 41), others: []), .tooLong)
        XCTAssertNil(VaultFinderName.problem(String(repeating: "a", count: 40), others: []))
        XCTAssertEqual(VaultFinderName.problem("a/b", others: []), .disallowedCharacter("/"))
        XCTAssertEqual(VaultFinderName.problem("a:b", others: []), .disallowedCharacter(":"))
        XCTAssertEqual(VaultFinderName.problem("a\u{0}b", others: []), .disallowedCharacter("\u{0}"))
        XCTAssertEqual(VaultFinderName.problem("tab\there", others: []), .disallowedCharacter("\t"))
        XCTAssertEqual(VaultFinderName.problem("emoji 🦈", others: []), .disallowedCharacter("🦈"))
    }

    func testFinderNamesMustBeUniqueAsFolders() {
        // macOS drops spaces in the CloudStorage folder name and APFS ignores case.
        XCTAssertEqual(VaultFinderName.problem("cryptomako", others: ["CryptoMako"]), .duplicate("CryptoMako"))
        XCTAssertEqual(VaultFinderName.problem("My Vault", others: ["MyVault"]), .duplicate("MyVault"))
        XCTAssertEqual(VaultFinderName.problem("Cafe\u{301}", others: ["Café"]), .duplicate("Café"), "NFC")
        XCTAssertNil(VaultFinderName.problem("Work", others: ["CryptoMako"]))
        XCTAssertEqual(VaultFinderName.normalize("  Work  "), "Work")
    }

    func testSuggestedNameFromBucket() {
        var s = legacySettings()
        s.bucket = "fotos"
        s.prefix = ""
        XCTAssertEqual(VaultFinderName.suggested(for: s, others: []), "fotos")
        s.prefix = "backups/familia/"
        XCTAssertEqual(VaultFinderName.suggested(for: s, others: []), "fotos-familia")
        s.prefix = ""
        XCTAssertEqual(VaultFinderName.suggested(for: s, others: ["fotos"]), "fotos 2")
        XCTAssertEqual(VaultFinderName.suggested(for: s, others: ["fotos", "Fotos 2"]), "fotos 3")
        s.bucket = ".weird:name"
        let w = VaultFinderName.suggested(for: s, others: [])
        XCTAssertNil(VaultFinderName.problem(w, others: []), w)
        s.bucket = ""
        XCTAssertEqual(VaultFinderName.suggested(for: s, others: []), "Vault")
        s.bucket = String(repeating: "b", count: 60)
        XCTAssertEqual(VaultFinderName.suggested(for: s, others: []).count, 40)
        let long = VaultFinderName.suggested(for: s, others: [String(repeating: "b", count: 40)])
        XCTAssertNil(VaultFinderName.problem(long, others: [String(repeating: "b", count: 40)]), long)
    }
}
