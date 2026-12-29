import AppKit
import CryptoMakoS3
import CryptoMakoShared
import CryptoMakoVault
import Combine
import FileProvider
import Foundation
import OSLog
import SwiftUI

/// App-wide state for the main window and the menu-bar status item: the list of
/// vaults (`VaultController`, one per entry in `vaults.json`), Backup sources and
/// the Backup engine, the optional FUSE sync volume, transfer metrics and prefs.
@MainActor
final class VaultAppModel: ObservableObject {
    typealias Status = VaultController.Status
    typealias StageLamp = VaultController.StageLamp
    typealias ListMode = VaultController.ListMode

    /// Every vault, in `vaults.json` order.
    @Published private(set) var vaults: [VaultController] = []
    /// vaults.json as last written.
    private(set) var store = VaultProfilesStore()
    /// App-level message (Backup tab, sync volume, migration). Vault messages live on each vault.
    @Published var detail = ""
    /// vaults.json exists but can't be read: nothing may write it until it is fixed.
    private(set) var vaultsFileUnreadable = false
    /// Why the last Backup / Sync start request did not start, shown on the Backup tab.
    @Published var backupStartError = ""
    @Published var transfer = TransferSnapshot.empty
    @Published var backupSources: [BackupSource] = []
    let backupSync = BackupSyncEngine()
    let fuseMount = FuseMountController.shared
    @Published var rcloneLog: String = ""
    /// Vault the running Backup writes into (nil when idle).
    @Published private(set) var backupVaultID: String?
    /// Destination vault name of the current / last backup group (status lines).
    @Published private(set) var lastBackupVaultName: String?
    /// Remaining destination groups of a multi-vault "Backup all".
    @Published private var pendingBackupGroups: [(vaultID: String, sources: [BackupSource])] = []

    var hasPendingBackupGroups: Bool { !pendingBackupGroups.isEmpty }
    var isBackupBusy: Bool { backupSync.isRunning || !pendingBackupGroups.isEmpty }
    private var backupRunToken = 0

    /// Main window tabs (Vaults / Backup / Settings). Driven by TabView + ⌘,.
    enum MainTab: Hashable {
        case vault
        case backup
        case settings
    }

    /// Optional Settings subsection to scroll/highlight when opening from Backup links or menu.
    enum SettingsSection: String, Hashable {
        case about
        case network
        case transferMode
        case bandwidth
        case syncWorkers
        case excludes
    }

    let tabSelection = MainTabSelection()
    let spaceReclaimer = SpaceReclaimer()
    private var autoEvictionTask: Task<Void, Never>?
    private var didLoadOnce = false
    private var vaultObservers: [String: AnyCancellable] = [:]
    private var vaultStatusObservers: [String: AnyCancellable] = [:]
    let backupStatusWriter = BackupStatusWriter()
    private var lastRunBySourceID: [String: BackupStatusLastRun] = [:]
    private var activeBackupRun: ActiveBackupRunTracker?
    private var backupStatusRefreshTask: Task<Void, Never>?

    private struct ActiveBackupRunTracker {
        let runId: String
        let startedAt: Date
        let engine: BackupStatusEngine
        let vaultID: String
        let vaultName: String
        let destinationEndpoint: String?
        let destinationBucket: String?
        let destinationPrefix: String?
        let sources: [BackupSource]
        let mode: BackupStatusTransferMode
        let token: Int?
    }
    var selectedTab: MainTab {
        get { tabSelection.selection }
        set { tabSelection.selection = newValue }
    }
    @Published var textSize: AppPreferences.TextSize = AppPreferences.load().textSize
    @Published var settingsFocus: SettingsSection? = nil

    func openSettings(section: SettingsSection? = nil) {
        settingsFocus = section
        selectedTab = .settings
    }

    var bundledApp: Bool {
        Bundle.main.bundleURL.pathExtension == "app"
    }

    private static let log = CMLog(category: "vaults")

    // MARK: - Aggregates (menu bar, Backup tab)

    var anyUnlocked: Bool { vaults.contains { $0.isUnlocked } }
    var anyBusy: Bool { vaults.contains { $0.busy } }

    /// Menu-bar indicator: green if any vault is unlocked, orange while connecting.
    var aggregateStatus: Status {
        if vaults.contains(where: { $0.status == .connecting }) { return .connecting }
        if anyUnlocked { return .unlocked }
        if vaults.contains(where: { $0.status == .error }) { return .error }
        return .locked
    }

    /// Vault the window-level Finder menu acts on: first mounted, else first unlocked, else first.
    var focusedVault: VaultController? {
        vaults.first { $0.isUnlocked && $0.isMounted } ?? vaults.first { $0.isUnlocked } ?? vaults.first
    }

    func vault(id: String?) -> VaultController? {
        guard let id else { return nil }
        return vaults.first { $0.id == id }
    }

    func otherVaultNames(except id: String?) -> [String] {
        vaults.filter { $0.id != id }.map(\.name)
    }

    /// What Finder shows for every other vault (Finder names must not share a folder).
    func otherFinderNames(except id: String?) -> [String] {
        vaults.filter { $0.id != id }.map(\.finderDisplayName)
    }

    func owner(ofDomainIdentifier domainID: String, except id: String) -> VaultController? {
        vaults.first { $0.id != id && $0.domainIdentifier == domainID }
    }

    // MARK: - Launch + migration

    func load() {
        backupSources = BackupSourcesStore.load().sources
        if didLoadOnce {
            // Window re-appeared: refresh lamps only — do not re-run auto-unlock.
            Task { await refreshMountState() }
            refreshTransfers()
            return
        }
        didLoadOnce = true
        lastRunBySourceID = backupStatusWriter.loadLastRunsBySource()
        // Fail closed until this launch unlocks: the extension must not unlock on its own.
        // (Each vault re-marks its own lock file in bootstrap; this covers the
        // legacy file even if vaults.json cannot be read.)
        VaultLockState.markLocked(at: VaultStateFiles.legacy().lockState)
        FuseTempFiles.sweep()
        do {
            let (loaded, outcome) = try VaultProfilesStore.loadOrMigrate()
            store = loaded
            switch outcome {
            case .migratedLegacyVault:
                Self.log.info?.notice("migration: single-vault settings became vault #1 (legacy files kept in place)")
            case .alreadyMigrated, .freshInstall:
                break
            }
        } catch let unreadable as VaultProfilesStore.UnreadableError {
            // Show why and change nothing: no vaults are loaded, and adding one is refused,
            // so vaults.json is never overwritten while it can't be read.
            Self.log.error?.error("vaults.json unreadable: \(unreadable.reason, privacy: .public)")
            vaultsFileUnreadable = true
            detail = unreadable.errorDescription ?? unreadable.reason
        } catch {
            // Never lose the single vault: run it from the legacy settings without vaults.json.
            Self.log.error?.error("migration: could not write vaults.json: \(LogRedaction.describe(error), privacy: .public)")
            if let legacy = VaultSettings.load(), legacy.hasAnyConnectionValue {
                store = VaultProfilesStore(profiles: [VaultProfile(
                    name: VaultProfilesStore.legacyDomainDisplayName, settings: legacy, usesLegacyStorage: true
                )])
            }
            detail = "Could not save vaults.json (\(error.localizedDescription)). Adding vaults is disabled until this is fixed."
        }
        vaults = store.profiles.map { VaultController(profile: $0, app: self) }
        observeVaults()
        if bundledApp {
            _ = ensureFileProviderExtensionEnabled()
        }
        for vault in vaults {
            vault.bootstrap(autoUnlock: true)
        }
        writeBackupStatusSnapshot()
        Task {
            await self.adoptLegacyDomainIfNeeded()
            // Locked at launch (no auto reconnect): keep Finder disconnected, as 1.0.23 did,
            // or, with "Remove from Mac when locked", make sure no domain is left registered
            // (quit or crash before removal finished). Only that vault's own domain.
            for vault in self.vaults where self.bundledApp && !vault.settings.autoReconnect && !vault.isUnlocked {
                if LockRemovalLaunchPolicy.shouldRemoveDomainAtLaunch(
                    removeFromMacWhenLocked: vault.removeFromMacWhenLocked,
                    willAutoUnlock: false,
                    domainRegistered: await vault.hasRegisteredDomain()
                ) {
                    await vault.lockRemovingFromMac(context: .launch)
                } else if !vault.removeFromMacWhenLocked {
                    await vault.disconnectFinder(waitForRemoteIdle: false)
                }
            }
            await self.disconnectOrphanDomains()
            await self.refreshMountState()
            self.writeBackupStatusSnapshot()
        }
        refreshTransfers()
        startAutoEvictionScheduler()
    }

    /// vault #1 keeps the Finder domain 1.0.23 registered (same identifier, same
    /// folder, downloads and pending uploads) — recorded before its first unlock.
    private func adoptLegacyDomainIfNeeded() async {
        guard bundledApp, store.legacyProfile?.domainIdentifier == nil,
              let domains = try? await NSFileProviderManager.domains() else { return }
        var next = store
        next.profiles = vaults.map(\.profile)
        if next.adoptLegacyDomain(registeredDomainIDs: domains.map(\.identifier.rawValue)),
           let legacy = next.legacyProfile, let vault = vault(id: legacy.id), let id = legacy.domainIdentifier
        {
            vault.adoptDomainIdentifier(id)
            try? persistProfiles()
            Self.log.info?.notice("migration: vault #1 keeps its existing Finder domain")
        }
    }

    /// A registered CryptoMako domain no vault claims stays disconnected (the
    /// extension refuses it anyway). Never removed here: it may hold changes.
    private func disconnectOrphanDomains() async {
        guard bundledApp, let domains = try? await NSFileProviderManager.domains() else { return }
        let current = VaultProfilesStore(profiles: vaults.map(\.profile))
        for d in domains where !d.isDisconnected && current.profile(forDomainIdentifier: d.identifier.rawValue) == nil {
            try? await NSFileProviderManager(for: d)?.disconnect(
                reason: "This Finder location is not linked to a vault in CryptoMako.",
                options: .temporary
            )
        }
    }

    func observeVaults() {
        vaultObservers = [:]
        vaultStatusObservers = [:]
        for vault in vaults {
            // Forward each vault's changes so the menu bar and window lists refresh.
            vaultObservers[vault.id] = vault.objectWillChange
                .sink { [weak self] _ in self?.objectWillChange.send() }
            // Refresh status.json on meaningful vault state/config changes (debounced).
            vaultStatusObservers[vault.id] = Publishers.MergeMany(
                vault.$status.map { _ in () }.eraseToAnyPublisher(),
                vault.$isMounted.map { _ in () }.eraseToAnyPublisher(),
                vault.$finderURL.map { _ in () }.eraseToAnyPublisher(),
                vault.$endpointReachable.map { _ in () }.eraseToAnyPublisher(),
                vault.$name.map { _ in () }.eraseToAnyPublisher(),
                vault.$settings.map { _ in () }.eraseToAnyPublisher()
            )
            .dropFirst(6)
            .sink { [weak self] _ in self?.scheduleBackupStatusSnapshot() }
        }
    }

    /// Write vaults.json (verified) and, for the migrated vault, the legacy
    /// settings.json / poc.json mirror the CLI and older tools read.
    func persistProfiles() throws {
        if vaultsFileUnreadable, let url = VaultProfilesStore.defaultURL {
            // Re-read for the current reason; never overwrite a file we couldn't parse.
            _ = try VaultProfilesStore.read(from: url)
            vaultsFileUnreadable = false
        }
        var next = store
        next.profiles = vaults.map(\.profile)
        if let id = next.syncVolumeVaultID, next.profile(id: id) == nil {
            next.syncVolumeVaultID = nil
        }
        try next.save()
        store = next
        if let legacy = next.legacyProfile {
            try legacy.settings.save()
        }
        writeBackupStatusSnapshot()
    }

    // MARK: - Add / remove vaults

    /// Add a vault from the Add Vault sheet. Secrets go straight to its own Keychain items.
    @discardableResult
    func addVault(name rawName: String, finderName rawFinderName: String = "", settings: VaultSettings, secretKey: String, password: String) throws -> VaultController {
        let name = VaultFinderName.normalize(rawName)
        if let problem = VaultFinderName.problem(name, others: vaults.map(\.name)) {
            throw NSError(domain: "CryptoMako", code: 10, userInfo: [NSLocalizedDescriptionKey: problem.description])
        }
        let finderName = VaultFinderName.storedFinderName(rawFinderName)
        let shown = finderName ?? VaultFinderName.defaultFinderName(forVaultName: name)
        if let problem = VaultFinderName.finderNameProblem(shown, others: vaults.map(\.finderDisplayName)) {
            throw NSError(domain: "CryptoMako", code: 10, userInfo: [NSLocalizedDescriptionKey: "Name in Finder: \(problem.description)"])
        }
        var normalized = settings
        normalized.normalizeForSave()
        // A fresh install has no legacy vault: the first vault added takes the legacy
        // names so the CLI keeps working with it.
        let legacy = vaults.isEmpty && store.legacyProfile == nil
        let profile = VaultProfile(name: name, settings: normalized, usesLegacyStorage: legacy, finderName: finderName)
        let vault = VaultController(profile: profile, app: self)
        vaults.append(vault)
        do {
            try persistProfiles()
        } catch {
            vaults.removeAll { $0.id == vault.id }
            throw error
        }
        observeVaults()
        if !secretKey.isEmpty {
            try CredentialStore.saveSharedOrLocal(secretKey, account: vault.files.secretKeyAccount)
        }
        if !password.isEmpty {
            try CredentialStore.saveSharedOrLocal(password, account: vault.files.passwordAccount)
        }
        vault.bootstrap(autoUnlock: false)
        return vault
    }

    /// Why a vault cannot be removed right now (nil = can remove).
    func removeBlockedReason(_ vault: VaultController) -> String? {
        if isBackupRunning(into: vault.id) { return "A backup into \(vault.name) is running." }
        if TransferMetrics.load(vaultID: vault.id).inFlight > 0 { return "Uploads into this vault are in flight. Wait until they finish." }
        return nil
    }

    /// Remove a vault: lock, remove its Finder location (after uploads quiet),
    /// delete its Keychain items and state files. Nothing is deleted from S3.
    func removeVault(_ vault: VaultController) async -> String? {
        if let reason = removeBlockedReason(vault) { return reason }
        vault.lock(respectRemoveSetting: false)
        await vault.removeDomain(cleanupLeftoverFolder: true, waitForRemoteIdle: true)
        vault.stopBackgroundWork()
        vault.deleteStoredSecretsAndState()
        TransferMetrics.forget(vaultID: vault.id)
        vaults.removeAll { $0.id == vault.id }
        observeVaults()
        // Sources that pointed there keep the removed vault's ID: the Backup tab
        // flags them ("destination removed") and they don't run until another
        // vault is picked, instead of silently going to a different vault.
        do {
            try persistProfiles()
        } catch {
            return "Removed, but vaults.json could not be saved: \(error.localizedDescription)"
        }
        return nil
    }

    // MARK: - Lock / unlock all

    func lockAll() {
        for vault in vaults where vault.isUnlocked || vault.status == .connecting {
            vault.lockFromUser()
        }
    }

    /// Unlock every vault that has saved credentials (menu bar, scripts).
    func unlockAllFromMenu() async -> Bool {
        var anyFailed = false
        for vault in vaults where !vault.isUnlocked {
            if !(await vault.unlockFromMenu()) { anyFailed = true }
        }
        return !anyFailed
    }

    /// Called by a vault right before it drops its session.
    func vaultWillLock(_ vault: VaultController) {
        if backupVaultID == vault.id {
            cancelBackupSync()
        } else {
            pendingBackupGroups.removeAll { $0.vaultID == vault.id }
        }
        if syncVolumeVault?.id == vault.id {
            RcloneDriver.cancel()
            fuseMount.unmount()
        }
    }

    func vaultDidUnlock(_ vault: VaultController) {}

    func refreshMountState() async {
        let domains = (try? await NSFileProviderManager.domains()) ?? []
        for vault in vaults {
            await vault.refreshMountState(domains: domains)
        }
    }

    func refreshFinderMountAll() async {
        for vault in vaults where vault.isUnlocked {
            await vault.refreshFinderMount()
        }
    }

    /// `--cleanup-mount`: remove every CryptoMako Finder location and leftover folders.
    func unmountAllDomains(cleanupLeftoverFolder: Bool) async {
        var removed = 0
        var errors: [String] = []
        let domains = (try? await NSFileProviderManager.domains()) ?? []
        for d in domains {
            do {
                try await NSFileProviderManager.remove(d)
                removed += 1
            } catch {
                errors.append("\(d.identifier.rawValue): \(error.localizedDescription)")
            }
        }
        if cleanupLeftoverFolder {
            for d in domains {
                _ = VaultController.removeFolderTree(VaultController.cloudStorageFolder(forName: d.displayName))
            }
        }
        await refreshMountState()
        detail = errors.isEmpty
            ? "Unmounted \(removed) Finder location\(removed == 1 ? "" : "s")."
            : "Unmount issues: \(errors.joined(separator: "; "))"
    }

    func refreshTransfers() {
        // Publish only on change: every assignment fires objectWillChange and
        // re-renders the window + status item even when nothing moved.
        let next = TransferMetrics.load()
        if next != transfer { transfer = next }
    }

    func resetTransferMetrics() {
        TransferMetrics.reset()
        refreshTransfers()
    }

    func clearTransferFailureHistory() {
        TransferMetrics.clearFailureHistory()
        refreshTransfers()
    }

    func retryFailedTransfers() {
        refreshTransfers()
        let sourceIDs = Set(
            transfer.currentRunUnresolvedFailures
                .filter(\.retryable)
                .compactMap(\.sourceID)
        )
        guard !sourceIDs.isEmpty else {
            detail = "No retryable Backup failures are associated with a current source."
            return
        }
        startBackupSync(sourceIDs: sourceIDs)
    }


    // MARK: - FUSE + rclone

    /// Vault the optional macFUSE sync volume is attached to (Backup tab picker).
    var syncVolumeVault: VaultController? {
        vault(id: store.syncVolumeVaultID) ?? vault(id: store.legacyProfile?.id) ?? vaults.first
    }

    func setSyncVolumeVault(_ id: String) {
        guard id != syncVolumeVault?.id else { return }
        if fuseMount.isMounted { fuseMount.unmount() }
        store.syncVolumeVaultID = id
        try? persistProfiles()
    }

    func mountSyncVolume() {
        guard let vault = syncVolumeVault, vault.isUnlocked, let session = vault.activeSession else {
            detail = "Unlock \(syncVolumeVault?.name ?? "the vault") before mounting the sync volume."
            return
        }
        fuseMount.mount(session: session)
        detail = fuseMount.isMounted
            ? "Sync volume mounted at \(FuseMountController.preferredMountURL.path)"
            : (fuseMount.lastError ?? "Mounting sync volume…")
    }

    func unmountSyncVolume() {
        fuseMount.unmount()
        detail = "Sync volume unmounted."
    }

    func startRcloneBackupSync() {
        let isSyncMode = AppPreferences.load().backupTransferMode == .sync
        guard let vault = syncVolumeVault, vault.isUnlocked, let session = vault.activeSession else {
            refuseBackupStart("Unlock \(syncVolumeVault?.name ?? "the vault") first.", isSyncMode: isSyncMode)
            return
        }
        // rclone writes into the one FUSE volume: only sources that back up into that vault.
        let mine = backupSources.filter { BackupDestinations.effectiveVaultID(for: $0, store: currentStore) == vault.id }
        guard !mine.isEmpty else {
            refuseBackupStart("No backup folders go to \(vault.name) (the sync volume's vault).", isSyncMode: isSyncMode)
            return
        }
        let sources: [BackupSource]
        do {
            sources = try prepareBackupSourcesForSync(mine)
            try BackupPathOverlap.throwIfOverlapping(sources)
        } catch {
            refuseBackupStart(error.localizedDescription, isSyncMode: isSyncMode)
            return
        }
        guard RcloneDriver.isAvailable else {
            refuseBackupStart("rclone not found — brew install rclone", isSyncMode: isSyncMode)
            return
        }
        backupStartError = ""
        if !fuseMount.isMounted {
            fuseMount.mount(session: session)
        }
        rcloneLog = ""
        detail = "rclone sync into FUSE mount…"
        let mountPath = FuseMountController.preferredMountURL.path
        let statusMode: BackupStatusTransferMode = isSyncMode ? .sync : .backup
        let rcloneTracker = makeActiveRunTracker(
            engine: .rclone,
            vault: vault,
            sources: sources,
            mode: statusMode,
            token: nil
        )
        activeBackupRun = rcloneTracker
        writeBackupStatusSnapshot()
        Task.detached { [weak self] in
            // Wait briefly for mount notification
            for _ in 0..<50 {
                let mounted = await MainActor.run { self?.fuseMount.isMounted ?? false }
                if mounted { break }
                try? await Task.sleep(nanoseconds: 100_000_000)
            }
            guard await MainActor.run(body: { self?.fuseMount.isMounted ?? false }) else {
                await MainActor.run { [weak self] in
                    let msg = self?.fuseMount.lastError ?? "FUSE mount did not come up."
                    self?.refuseBackupStart(msg, isSyncMode: isSyncMode)
                    self?.finalizeBackupRun(
                        tracker: rcloneTracker,
                        outcome: .failed,
                        filesUploaded: 0,
                        filesDeleted: 0,
                        bytesUploaded: 0,
                        error: msg
                    )
                }
                return
            }
            var failures = 0
            var lastErrorMessage: String?
            for source in sources {
                do {
                    let code = try RcloneDriver.copy(
                        source: source.path,
                        fuseMount: mountPath,
                        vaultFolder: source.vaultFolderName
                    ) { chunk in
                        Task { @MainActor in
                            self?.rcloneLog.append(chunk)
                            if self?.rcloneLog.count ?? 0 > 8000 {
                                self?.rcloneLog = String(self?.rcloneLog.suffix(6000) ?? "")
                            }
                        }
                    }
                    if code != 0 {
                        failures += 1
                        lastErrorMessage = "rclone exited with status \(code)"
                    } else {
                        let sid = source.id
                        await MainActor.run {
                            self?.markBackupSourceFullySynced(sid)
                        }
                    }
                } catch {
                    failures += 1
                    lastErrorMessage = BackupStatusRedaction.redact(error: error)
                    await MainActor.run {
                        self?.detail = error.localizedDescription
                    }
                }
            }
            let finalFailures = failures
            let finalError = lastErrorMessage
            await MainActor.run { [weak self] in
                self?.detail = finalFailures == 0
                    ? "rclone finished into \(mountPath) (remote puts via FUSE)."
                    : "rclone finished with \(finalFailures) failure(s) — see log."
                self?.finalizeBackupRun(
                    tracker: rcloneTracker,
                    outcome: finalFailures == 0 ? .succeeded : .failed,
                    filesUploaded: 0,
                    filesDeleted: 0,
                    bytesUploaded: 0,
                    error: finalFailures == 0 ? nil : (finalError ?? "rclone finished with \(finalFailures) failure(s)")
                )
            }
        }
    }

    // MARK: - Backup sources

    func persistBackupSources() {
        let store = BackupSourcesStore(sources: backupSources)
        do {
            try store.save()
        } catch {
            detail = "Could not save backup sources: \(error.localizedDescription)"
        }
        writeBackupStatusSnapshot()
    }

    /// Stamp a source after one complete successful run (native Sync or rclone+FUSE).
    /// Cancel / failure must not call this. Safe to call from MainActor.
    func markBackupSourceFullySynced(_ sourceID: String, at date: Date = Date()) {
        guard let idx = backupSources.firstIndex(where: { $0.id == sourceID }) else { return }
        backupSources[idx].lastFullSyncAt = date
        persistBackupSources()
    }

    /// Remount SMB sources (bookmark / NetFS) and refresh persisted paths before Sync.
    /// Fail-closed: throws if any SMB share cannot be mounted — never pretend the tree is empty.
    func prepareBackupSourcesForSync(_ sources: [BackupSource]) throws -> [BackupSource] {
        var prepared: [BackupSource] = []
        var changed = false
        for var source in sources {
            if source.isSMB {
                _ = try SMBBackupMount.ensureMounted(&source)
                if let idx = backupSources.firstIndex(where: { $0.id == source.id }),
                   backupSources[idx] != source
                {
                    backupSources[idx] = source
                    changed = true
                }
            } else {
                let url = URL(fileURLWithPath: source.path, isDirectory: true)
                var isDir: ObjCBool = false
                guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir), isDir.boolValue else {
                    throw SMBBackupMount.MountError.volumeUnavailable(source.path)
                }
            }
            prepared.append(source)
        }
        if changed {
            persistBackupSources()
        }
        return prepared
    }

    func addBackupFolder() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = true
        panel.message = "Choose folders to sync into the vault (under Backups/)"
        panel.prompt = "Add"
        guard panel.runModal() == .OK else { return }
        var softWarn: String?
        for url in panel.urls {
            let path = url.path
            // Deduplicate by resolved path when possible (parity with Windows Resolve).
            let resolved: String
            do { resolved = try BackupPathOverlap.resolve(path) }
            catch { resolved = path }
            if backupSources.contains(where: {
                (try? BackupPathOverlap.resolve($0.path)) == resolved || $0.path == path
            }) { continue }
            if softWarn == nil {
                softWarn = BackupPathOverlap.softWarnOnAdd(existing: backupSources, candidatePath: path)
            }
            var source = BackupSource(path: (try? BackupPathOverlap.resolve(path)) ?? path)
            // If the user picked an already-mounted network volume, stamp it as SMB when possible.
            if SMBBackupMount.looksLikeNetworkVolume(url) {
                source.kind = .smb
                source.bookmarkData = SMBBackupMount.makeBookmark(for: url)
            }
            source.vaultFolderName = BackupPathOverlap.uniqueVaultFolderName(
                preferred: source.vaultFolderName,
                existing: backupSources
            )
            backupSources.append(source)
        }
        persistBackupSources()
        if let softWarn {
            detail = softWarn
        }
    }

    /// Mount `smb://…`, optionally let the user pick a subfolder on the mounted volume, store password in Keychain.
    /// - Parameter promptForSubfolder: When true (default), shows Use share root / Choose folder after a successful mount.
    /// Validates the URL, checks the server is reachable on the SMB port, mounts off the main thread
    /// (cancel the calling Task to stop at once) and only then saves the source. A failed or
    /// cancelled add never persists anything, so nothing retries a bad share at launch.
    @discardableResult
    func addSMBShare(
        urlString: String,
        username: String?,
        password: String,
        promptForSubfolder: Bool = true,
        onPhase: @escaping @MainActor @Sendable (SMBAddPhase) -> Void = { _ in }
    ) async throws -> Bool {
        let target = try SMBAddTarget.parse(urlString)
        let normalized = target.normalized
        if backupSources.contains(where: { $0.isSMB && $0.smbURL == normalized }) {
            detail = "That SMB share is already in the list."
            return false
        }
        let user = username?.trimmingCharacters(in: .whitespacesAndNewlines)
        let cleanUser = (user?.isEmpty == false) ? user : nil
        let relay: @Sendable (SMBAddPhase) -> Void = { phase in
            Task { @MainActor in onPhase(phase) }
        }
        return try await SMBAddFlow.run(
            target: target,
            onPhase: onPhase,
            preflight: { t in await SMBBackupMount.preflight(host: t.host, port: t.probePort) },
            mount: { t in
                try await SMBBackupMount.mountForAdd(target: t, username: cleanUser, password: password, onPhase: relay)
            },
            commit: { mounted in
                try self.commitSMBShare(
                    mounted: mounted,
                    normalized: normalized,
                    cleanUser: cleanUser,
                    password: password,
                    promptForSubfolder: promptForSubfolder
                )
            }
        )
    }

    /// Runs on the main actor only after a successful mount.
    private func commitSMBShare(
        mounted: URL,
        normalized: String,
        cleanUser: String?,
        password: String,
        promptForSubfolder: Bool
    ) throws -> Bool {
        if backupSources.contains(where: { $0.isSMB && $0.smbURL == normalized }) {
            detail = "That SMB share is already in the list."
            return false
        }
        var selected = mounted
        if promptForSubfolder {
            let alert = NSAlert()
            alert.messageText = "SMB share mounted"
            alert.informativeText = "Mounted at \(mounted.path). Use the share root, or pick a subfolder inside the share. (macOS may have prompted to connect / allow Local Network.)"
            alert.addButton(withTitle: "Use share root")
            alert.addButton(withTitle: "Choose folder…")
            alert.addButton(withTitle: "Cancel")
            let response = alert.runModal()
            if response == .alertThirdButtonReturn {
                // User cancelled after mount — do not add; leave the OS mount as-is.
                detail = "SMB mount left at \(mounted.path); source not added."
                return false
            }
            if response == .alertSecondButtonReturn {
                if let picked = SMBBackupMount.pickFolderUnderMountedShare(startingAt: mounted) {
                    selected = picked
                }
                // Cancelled panel → keep share root (one-click still works).
            }
        }

        var source = BackupSource(
            path: selected.path,
            kind: .smb,
            smbURL: normalized,
            smbUsername: cleanUser,
            bookmarkData: SMBBackupMount.makeBookmark(for: selected)
        )
        source.vaultFolderName = BackupPathOverlap.uniqueVaultFolderName(
            preferred: source.vaultFolderName,
            existing: backupSources
        )
        try SMBBackupMount.savePassword(password, for: source)
        let softWarn = BackupPathOverlap.softWarnOnAdd(existing: backupSources, candidatePath: source.path)
        backupSources.append(source)
        persistBackupSources()
        let pathNote = selected.path == mounted.path ? selected.path : "\(selected.path) (share \(normalized))"
        detail = softWarn ?? "Added SMB source \(normalized) → \(pathNote)"
        return true
    }

    func removeBackupSource(_ id: String) {
        if let removed = backupSources.first(where: { $0.id == id }), removed.isSMB {
            SMBBackupMount.deletePassword(for: removed)
            // Do not force-unmount — the user may have mounted the share outside the app.
        }
        backupSources.removeAll { $0.id == id }
        persistBackupSources()
    }

    func startBackupSync(sourceID: String? = nil) {
        startBackupSync(sourceIDs: sourceID.map { Set([$0]) })
    }

    func isBackupRunning(into vaultID: String) -> Bool {
        (backupSync.isRunning && backupVaultID == vaultID) || pendingBackupGroups.contains { $0.vaultID == vaultID }
    }

    /// Destination vault for a source (its pick, else vault #1; nil when removed).
    func destinationVault(for source: BackupSource) -> VaultController? {
        vault(id: BackupDestinations.effectiveVaultID(for: source, store: currentStore))
    }

    /// What the Backup tab shows next to a source.
    func destinationState(for source: BackupSource) -> BackupDestinationState {
        switch BackupDestinations.resolve(source, store: currentStore) {
        case .noVaults:
            return .noVaults
        case .missing:
            return .removed
        case .vault(let id):
            guard let v = vault(id: id) else { return .removed }
            let bucket = v.settings.isLocal ? v.settings.localVaultPath : v.profile.locationSummary
            return v.isUnlocked ? .ready(name: v.name, detail: bucket) : .locked(name: v.name, detail: bucket)
        }
    }

    /// One line per destination for the Backup all confirmation / status.
    func backupPlanSummary(sourceIDs: Set<String>? = nil) -> [String] {
        let selected = sourceIDs.map { ids in backupSources.filter { ids.contains($0.id) } } ?? backupSources
        var lines = BackupDestinations.grouped(selected, store: currentStore).map { g -> String in
            let v = vault(id: g.vaultID)
            let name = v?.name ?? "?"
            let state = v?.isUnlocked == true ? "" : " (locked, will be skipped)"
            return "\(g.sources.map(\.vaultFolderName).joined(separator: ", ")) → \(name)\(state)"
        }
        let missing = BackupDestinations.missingDestination(selected, store: currentStore)
        if !missing.isEmpty {
            lines.append("\(missing.map(\.vaultFolderName).joined(separator: ", ")) → destination removed (will be skipped)")
        }
        return lines
    }

    func setDestination(_ vaultID: String, for sourceID: String) {
        guard let idx = backupSources.firstIndex(where: { $0.id == sourceID }) else { return }
        backupSources[idx].destinationVaultID = vaultID
        persistBackupSources()
    }

    private var currentStore: VaultProfilesStore {
        var s = store
        s.profiles = vaults.map(\.profile)
        return s
    }

    /// Why Backup all cannot start (nil = can start).
    var backupStartBlockedReason: String? {
        let isSyncMode = AppPreferences.load().backupTransferMode == .sync
        let anyDestinationUnlocked = backupSources.contains { destinationVault(for: $0)?.isUnlocked == true }
        return BackupStartGate.disabledReason(
            isUnlocked: anyDestinationUnlocked,
            hasSources: !backupSources.isEmpty,
            isRunning: backupSync.isRunning,
            hasPendingGroups: !pendingBackupGroups.isEmpty,
            isSyncMode: isSyncMode
        )
    }

    private func refuseBackupStart(_ reason: String, isSyncMode: Bool) {
        detail = reason
        backupStartError = BackupStartGate.startFailedMessage(reason, isSyncMode: isSyncMode)
        Self.backupStartLog.error?.error("backup start refused: \(reason, privacy: .public)")
    }

    private func startBackupSync(sourceIDs: Set<String>?) {
        let isSyncMode = AppPreferences.load().backupTransferMode == .sync
        func refuse(_ reason: String) {
            refuseBackupStart(reason, isSyncMode: isSyncMode)
        }
        if backupSync.isRunning || !pendingBackupGroups.isEmpty {
            refuse(BackupStartGate.disabledReason(
                isUnlocked: true, hasSources: true, isRunning: true, hasPendingGroups: !pendingBackupGroups.isEmpty, isSyncMode: isSyncMode
            ) ?? "A run is already in progress.")
            return
        }
        let selected: [BackupSource]
        if let sourceIDs {
            selected = backupSources.filter { sourceIDs.contains($0.id) }
            guard !selected.isEmpty else {
                refuse("The affected backup folders are no longer in the list.")
                return
            }
        } else {
            guard !backupSources.isEmpty else {
                refuse("Add at least one folder to back up.")
                return
            }
            selected = backupSources
        }
        let missing = BackupDestinations.missingDestination(selected, store: currentStore)
        let groups = BackupDestinations.grouped(selected, store: currentStore)
        if groups.isEmpty, !missing.isEmpty {
            refuse("The destination vault of \(missing.map(\.vaultFolderName).joined(separator: ", ")) was removed. Pick a destination vault first.")
            return
        }
        let runnable = groups.filter { vault(id: $0.vaultID)?.isUnlocked == true }
        let skipped = groups.filter { vault(id: $0.vaultID)?.isUnlocked != true }.compactMap { vault(id: $0.vaultID)?.name }
        guard !runnable.isEmpty else {
            if let only = skipped.first, skipped.count == 1 {
                refuse("Unlock \(only) before syncing backups.")
            } else {
                refuse("Unlock the destination vaults before syncing backups.")
            }
            return
        }
        do {
            // Prepare (remount SMB) every source up front; fail closed before any put.
            for g in runnable { _ = try prepareBackupSourcesForSync(g.sources) }
            try BackupPathOverlap.throwIfDuplicateVaultFolders(backupSources)
            try BackupPathOverlap.throwIfOverlapping(runnable.flatMap(\.sources))
        } catch {
            refuse(error.localizedDescription)
            return
        }
        backupStartError = ""
        var skipNotes: [String] = []
        if !skipped.isEmpty {
            skipNotes.append("skipping locked vault\(skipped.count == 1 ? "" : "s") \(skipped.joined(separator: ", "))")
        }
        if !missing.isEmpty {
            skipNotes.append("skipping \(missing.map(\.vaultFolderName).joined(separator: ", ")) (destination vault removed)")
        }
        if !skipNotes.isEmpty {
            detail = skipNotes.joined(separator: "; ").prefix(1).uppercased() + skipNotes.joined(separator: "; ").dropFirst() + "."
        }
        pendingBackupGroups = runnable.map { g in
            (g.vaultID, g.sources.compactMap { s in backupSources.first { $0.id == s.id } })
        }
        Self.backupStartLog.info?.info("backup start groups=\(runnable.count, privacy: .public) mode=\(isSyncMode ? "sync" : "backup", privacy: .public)")
        runNextBackupGroup()
    }

    private func runNextBackupGroup() {
        guard !pendingBackupGroups.isEmpty else {
            backupVaultID = nil
            return
        }
        let isSyncMode = AppPreferences.load().backupTransferMode == .sync
        let group = pendingBackupGroups.removeFirst()
        let candidate = vault(id: group.vaultID)
        guard let vault = candidate, vault.isUnlocked, let session = vault.activeSession else {
            let reason = BackupStartGate.groupUnavailableReason(
                vaultName: candidate?.name,
                isUnlocked: candidate?.isUnlocked ?? false,
                hasActiveSession: candidate?.activeSession != nil,
                isSyncMode: isSyncMode
            ) ?? "The destination vault is not ready."
            refuseBackupStart(reason, isSyncMode: isSyncMode)
            runNextBackupGroup()
            return
        }
        let sources: [BackupSource]
        do {
            sources = try prepareBackupSourcesForSync(group.sources)
        } catch {
            refuseBackupStart(error.localizedDescription, isSyncMode: isSyncMode)
            runNextBackupGroup()
            return
        }
        let mode = AppPreferences.load().backupTransferMode
        let into = " into \(vault.name)"
        if sources.count == 1, let one = sources.first {
            detail = mode == .sync
                ? "Syncing Backups/\(one.vaultFolderName)/\(into) (puts + delete vault-only under that folder)…"
                : "Backing up Backups/\(one.vaultFolderName)/\(into) via direct remote puts (no vault deletes)…"
        } else {
            detail = mode == .sync
                ? "Syncing \(sources.count) backup folders\(into) (puts + delete vault-only under each Backups/<folder>/)…"
                : "Backing up \(sources.count) folders\(into) (Backups/…) via direct remote puts (no vault deletes)…"
        }
        backupVaultID = vault.id
        lastBackupVaultName = vault.name
        backupRunToken &+= 1
        let token = backupRunToken
        let statusMode: BackupStatusTransferMode = mode == .sync ? .sync : .backup
        activeBackupRun = makeActiveRunTracker(
            engine: .native,
            vault: vault,
            sources: sources,
            mode: statusMode,
            token: token
        )
        backupSync.sync(sources: sources, session: session, stateURL: vault.files.backupSyncState) { [weak self] sourceID in
            self?.markBackupSourceFullySynced(sourceID)
        }
        writeBackupStatusSnapshot()
        watchBackupSyncForFinderRefresh(vault: vault, token: token)
    }

    nonisolated private static let backupStartLog = CMLog(category: "backup-start")

    func clearBackupStartError() {
        backupStartError = ""
    }

    func cancelBackupSync() {
        pendingBackupGroups = []
        backupSync.cancel()
        backupVaultID = nil
    }

    private func watchBackupSyncForFinderRefresh(vault: VaultController, token: Int) {
        Task { [weak self] in
            guard let self else { return }
            var lastSignaled = FinderRefreshSignalCounts(filesUploaded: 0, filesDeleted: 0)
            var lastSignalAt: Date?
            // Give the engine a moment to flip to running.
            try? await Task.sleep(nanoseconds: 200_000_000)
            while self.backupSync.isRunning {
                try? await Task.sleep(nanoseconds: 3_000_000_000)
                let current = FinderRefreshSignalCounts(
                    filesUploaded: self.backupSync.filesUploaded,
                    filesDeleted: self.backupSync.filesDeleted
                )
                let elapsed = lastSignalAt.map { Date().timeIntervalSince($0) }
                if FinderRefreshSignalPolicy.shouldSignal(
                    lastSignaled: lastSignaled,
                    current: current,
                    elapsedSinceLastSignal: elapsed,
                    force: false
                ) {
                    await vault.signalFinderRefresh()
                    lastSignaled = current
                    lastSignalAt = Date()
                }
            }
            if token == self.backupRunToken {
                self.finalizeActiveNativeBackupRun(expectedToken: token)
                if case .finished = self.backupSync.state {
                    // Keep pendingBackupGroups intact until we advance after Finder refresh.
                } else {
                    // Cancelled or failed: clear queued groups immediately before awaiting
                    // Finder refresh so a subsequent Backup start is never blocked.
                    self.pendingBackupGroups = []
                    self.backupVaultID = nil
                }
            }
            await vault.signalFinderRefresh()
            guard token == self.backupRunToken else { return }
            if case .finished(let files, let bytes) = self.backupSync.state {
                let deleted = self.backupSync.filesDeleted
                let removedNote = deleted > 0 ? "; removed \(deleted) vault-only item(s)" : ""
                self.detail = "Finished\(self.vaults.count > 1 ? " (\(vault.name))" : "") — \(files) files, \(TransferSnapshot.formatBytes(bytes))\(removedNote). Source untouched. Refresh Finder (\(vault.name) → Backups/) or tap List root."
                self.runNextBackupGroup()
            } else {
                self.pendingBackupGroups = []
                self.backupVaultID = nil
            }
        }
    }


    /// Debug / DerivedData builds often leave the appex registered but **disabled**
    /// (`pluginkit` without a leading `+`). Mount then creates an empty CloudStorage
    /// folder and never enumerates. Re-enable before add(domain).
    @discardableResult
    func ensureFileProviderExtensionEnabled() -> String {
        let appex = Bundle.main.builtInPlugInsURL?
            .appendingPathComponent("CryptoMakoFileProvider.appex", isDirectory: true)
        var notes: [String] = []
        if let appex, FileManager.default.fileExists(atPath: appex.path) {
            let add = Process()
            add.executableURL = URL(fileURLWithPath: "/usr/bin/pluginkit")
            add.arguments = ["-a", appex.path]
            add.standardOutput = Pipe()
            add.standardError = Pipe()
            try? add.run()
            add.waitUntilExit()
            notes.append("pluginkit -a → \(add.terminationStatus)")
        } else {
            notes.append("appex path missing under PlugIns")
        }
        let enable = Process()
        enable.executableURL = URL(fileURLWithPath: "/usr/bin/pluginkit")
        enable.arguments = ["-e", "use", "-i", AppIdentifiers.extensionBundleID]
        enable.standardOutput = Pipe()
        enable.standardError = Pipe()
        try? enable.run()
        enable.waitUntilExit()
        notes.append("pluginkit -e use → \(enable.terminationStatus)")
        return notes.joined(separator: "; ")
    }

    /// Automatic policy (Settings → Finder storage). Off by default; checks every
    /// `AutoEvictionPolicy.intervalHours`, one mounted vault after another.
    func startAutoEvictionScheduler() {
        autoEvictionTask?.cancel()
        autoEvictionTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 10 * 60 * 1_000_000_000)
            while !Task.isCancelled {
                guard let self else { return }
                let policy = AppPreferences.load().autoEviction.clamped
                if policy.enabled {
                    for vault in self.vaults where vault.isUnlocked && vault.isMounted {
                        while self.spaceReclaimer.isRunning {
                            try? await Task.sleep(nanoseconds: 5_000_000_000)
                        }
                        vault.freeUpSpace(folder: nil, policy: policy, label: "Auto free up space in \(vault.name) (\(policy.summary))")
                    }
                }
                try? await Task.sleep(nanoseconds: UInt64(AutoEvictionPolicy.intervalHours * 3600) * 1_000_000_000)
            }
        }
    }
}

@MainActor
final class MainTabSelection: ObservableObject {
    @Published var selection: VaultAppModel.MainTab = .vault
}

extension VaultAppModel {
    /// "Import Vault…": pick a .cryptomako-vault file, enter the passphrase, add a new vault.
    /// Returns true when a vault was imported.
    @MainActor
    @discardableResult
    func importVaultFromFile() -> Bool {
        let panel = NSOpenPanel()
        panel.title = "Import Vault"
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.allowedContentTypes = [.cryptomakoVault, .data]
        guard panel.runModal() == .OK, let url = panel.url else { return false }
        guard let data = try? Data(contentsOf: url) else {
            Self.showImportError("Can't read \(url.lastPathComponent).")
            return false
        }
        // Retry on a wrong passphrase; stop on a damaged file.
        while true {
            guard let passphrase = PassphrasePrompt.askExisting(fileName: url.lastPathComponent) else { return false }
            let payload: VaultExportPayload
            do {
                payload = try VaultExportFile.open(data, passphrase: passphrase)
            } catch VaultExportFile.ExportError.wrongPassphraseOrDamaged {
                let alert = NSAlert()
                alert.alertStyle = .warning
                alert.messageText = "Wrong passphrase, or the file is damaged"
                alert.informativeText = "Nothing was imported."
                alert.addButton(withTitle: "Try Again")
                alert.addButton(withTitle: "Cancel")
                if alert.runModal() == .alertFirstButtonReturn { continue }
                return false
            } catch {
                Self.showImportError(error.localizedDescription)
                return false
            }
            do {
                let (vault, notes) = try addImportedVault(payload)
                Self.showImportSuccess(vault: vault, notes: notes)
                return true
            } catch {
                Self.showImportError(error.localizedDescription)
                return false
            }
        }
    }

    static func showImportSuccess(vault: VaultController, notes: [String]) {
        let alert = NSAlert()
        alert.messageText = "Imported \(vault.name)"
        alert.informativeText = (["The vault was added with its saved passwords. Unlock it to use it."] + notes).joined(separator: "\n")
        alert.runModal()
    }

    static func showImportError(_ message: String) {
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "Could not import the vault"
        alert.informativeText = message + "\n\nNothing was imported."
        alert.runModal()
    }

    /// Adds the imported vault as a NEW non-legacy profile (fresh id, per-vault
    /// Keychain items), even when this Mac has no vaults yet.
    @discardableResult
    func addImportedVault(_ payload: VaultExportPayload) throws -> (VaultController, [String]) {
        let plan = VaultImportPlanner.plan(payload, existing: vaults.map(\.profile))
        let vault = VaultController(profile: plan.profile, app: self)
        vaults.append(vault)
        do {
            try persistProfiles()
        } catch {
            vaults.removeAll { $0.id == vault.id }
            throw error
        }
        do {
            if !plan.s3SecretKey.isEmpty {
                try CredentialStore.saveSharedOrLocal(plan.s3SecretKey, account: vault.files.secretKeyAccount)
            }
            if !plan.vaultPassword.isEmpty {
                try CredentialStore.saveSharedOrLocal(plan.vaultPassword, account: vault.files.passwordAccount)
            }
        } catch {
            vaults.removeAll { $0.id == vault.id }
            try? persistProfiles()
            CredentialStore.delete(account: vault.files.secretKeyAccount)
            CredentialStore.delete(account: vault.files.passwordAccount)
            throw error
        }
        observeVaults()
        vault.bootstrap(autoUnlock: false)
        return (vault, plan.notes)
    }

    // MARK: - Machine-readable backup status (status.json + runs.jsonl)

    private func makeActiveRunTracker(
        engine: BackupStatusEngine,
        vault: VaultController,
        sources: [BackupSource],
        mode: BackupStatusTransferMode,
        token: Int?
    ) -> ActiveBackupRunTracker {
        ActiveBackupRunTracker(
            runId: UUID().uuidString,
            startedAt: Date(),
            engine: engine,
            vaultID: vault.id,
            vaultName: vault.name,
            destinationEndpoint: vault.settings.isLocal ? nil : vault.settings.endpoint,
            destinationBucket: vault.settings.isLocal ? nil : vault.settings.bucket,
            destinationPrefix: vault.settings.isLocal ? nil : vault.settings.normalizedPrefix,
            sources: sources,
            mode: mode,
            token: token
        )
    }

    private func finalizeActiveNativeBackupRun(expectedToken: Int) {
        guard let tracker = activeBackupRun,
              tracker.engine == .native,
              tracker.token == expectedToken
        else {
            return
        }
        let outcome: BackupStatusRunOutcome
        let filesUploaded: Int
        let bytesUploaded: Int64
        let errorMessage: String?
        switch backupSync.state {
        case .finished(let files, let bytes):
            outcome = .succeeded
            filesUploaded = files
            bytesUploaded = bytes
            errorMessage = nil
        case .failed(let message):
            if message == "Cancelled" {
                outcome = .cancelled
                errorMessage = nil
            } else {
                outcome = .failed
                errorMessage = message
            }
            filesUploaded = backupSync.filesUploaded
            bytesUploaded = backupSync.bytesUploaded
        case .idle, .running:
            outcome = .cancelled
            filesUploaded = backupSync.filesUploaded
            bytesUploaded = backupSync.bytesUploaded
            errorMessage = nil
        }
        finalizeBackupRun(
            tracker: tracker,
            outcome: outcome,
            filesUploaded: filesUploaded,
            filesDeleted: backupSync.filesDeleted,
            bytesUploaded: bytesUploaded,
            error: errorMessage
        )
    }

    private func finalizeBackupRun(
        tracker: ActiveBackupRunTracker,
        outcome: BackupStatusRunOutcome,
        filesUploaded: Int,
        filesDeleted: Int,
        bytesUploaded: Int64,
        error: String?
    ) {
        let finishedAt = Date()
        let record = BackupRunRecord(
            runId: tracker.runId,
            host: ProcessInfo.processInfo.hostName,
            platform: .macos,
            appVersion: AppVersion.displayString,
            engine: tracker.engine,
            startedAt: tracker.startedAt,
            finishedAt: finishedAt,
            status: outcome,
            vaultId: tracker.vaultID,
            vaultName: tracker.vaultName,
            destinationEndpoint: tracker.destinationEndpoint,
            destinationBucket: tracker.destinationBucket,
            destinationPrefix: tracker.destinationPrefix,
            sources: tracker.sources.map { s in
                BackupRunSourceSummary(
                    id: s.id,
                    label: s.vaultFolderName,
                    kind: s.isSMB ? .smb : .local,
                    sourcePath: s.path,
                    destinationFolder: "Backups/\(s.vaultFolderName)",
                    mode: tracker.mode
                )
            },
            filesUploaded: filesUploaded,
            filesDeleted: filesDeleted,
            bytesUploaded: bytesUploaded,
            error: error
        )
        backupStatusWriter.appendRunBestEffort(record)
        let lastRun = record.asLastRun
        for source in tracker.sources {
            lastRunBySourceID[source.id] = lastRun
        }
        if activeBackupRun?.runId == tracker.runId {
            activeBackupRun = nil
        }
        writeBackupStatusSnapshot()
    }

    func scheduleBackupStatusSnapshot() {
        backupStatusRefreshTask?.cancel()
        backupStatusRefreshTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 150_000_000)
            guard !Task.isCancelled else { return }
            self?.writeBackupStatusSnapshot()
        }
    }

    func writeBackupStatusSnapshot() {
        backupStatusRefreshTask?.cancel()
        backupStatusRefreshTask = nil
        let snapshot = buildBackupStatusSnapshot()
        backupStatusWriter.writeStatusBestEffort(snapshot)
    }

    private func buildBackupStatusSnapshot(now: Date = Date()) -> BackupStatusSnapshot {
        let transferMode: BackupStatusTransferMode = AppPreferences.load().backupTransferMode == .sync ? .sync : .backup
        let statusVaults = vaults.map { v -> BackupStatusVault in
            let isLocal = v.settings.isLocal
            return BackupStatusVault(
                id: v.id,
                name: v.name,
                storageMode: isLocal ? .local : .s3,
                endpoint: isLocal ? nil : v.settings.endpoint,
                bucket: isLocal ? nil : v.settings.bucket,
                prefix: isLocal ? nil : v.settings.normalizedPrefix,
                localPath: isLocal ? v.settings.localVaultPath : nil,
                unlocked: v.isUnlocked,
                mounted: v.isMounted,
                mountPath: v.isMounted ? v.finderURL?.path : nil,
                status: Self.statusString(for: v.pill)
            )
        }
        let storeSnapshot = currentStore
        let statusSources = backupSources.map { s -> BackupStatusSource in
            let destID = BackupDestinations.effectiveVaultID(for: s, store: storeSnapshot)
            let destVault = vault(id: destID)
            let smb: (server: String?, share: String?) = s.isSMB ? BackupStatusRedaction.parseSMBHostAndShare(from: s.smbURL) : (server: nil, share: nil)
            return BackupStatusSource(
                id: s.id,
                label: s.vaultFolderName,
                kind: s.isSMB ? .smb : .local,
                sourcePath: s.path,
                smbServer: smb.server,
                smbShare: smb.share,
                destinationVaultId: destID,
                destinationVaultName: destVault?.name,
                destinationFolder: "Backups/\(s.vaultFolderName)",
                mode: transferMode,
                lastFullSyncAt: s.lastFullSyncAt,
                lastRun: lastRunBySourceID[s.id]
            )
        }
        let active: BackupStatusActiveRun? = activeBackupRun.map { tracker in
            switch tracker.engine {
            case .native:
                return BackupStatusActiveRun(
                    runId: tracker.runId,
                    startedAt: tracker.startedAt,
                    engine: .native,
                    vaultId: tracker.vaultID,
                    vaultName: tracker.vaultName,
                    sourceIds: tracker.sources.map(\.id),
                    mode: tracker.mode,
                    phase: Self.phaseString(for: backupSync.phase),
                    filesUploaded: backupSync.filesUploaded,
                    filesDeleted: backupSync.filesDeleted,
                    bytesUploaded: backupSync.bytesUploaded,
                    totalFiles: backupSync.walkFinished ? backupSync.filesToUpload : nil,
                    totalBytes: backupSync.walkFinished ? backupSync.bytesToUpload : nil
                )
            case .rclone:
                return BackupStatusActiveRun(
                    runId: tracker.runId,
                    startedAt: tracker.startedAt,
                    engine: .rclone,
                    vaultId: tracker.vaultID,
                    vaultName: tracker.vaultName,
                    sourceIds: tracker.sources.map(\.id),
                    mode: tracker.mode,
                    phase: "running"
                )
            }
        }
        return BackupStatusSnapshot(
            updatedAt: now,
            host: ProcessInfo.processInfo.hostName,
            platform: .macos,
            appVersion: AppVersion.displayString,
            vaults: statusVaults,
            sources: statusSources,
            activeRun: active
        )
    }

    private static func statusString(for pill: VaultController.Pill) -> String {
        switch pill {
        case .locked: return "locked"
        case .unlocking: return "unlocking"
        case .unlocked: return "unlocked"
        case .mounted: return "mounted"
        case .offline: return "offline"
        case .error: return "error"
        }
    }

    private static func phaseString(for phase: BackupSyncEngine.Phase) -> String {
        switch phase {
        case .idle: return "idle"
        case .preparing: return "preparing"
        case .walking: return "scanning"
        case .uploading: return "uploading"
        case .pruning: return "pruning"
        case .finishing: return "finishing"
        }
    }
}
