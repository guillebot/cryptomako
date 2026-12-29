import AppKit
import Combine
import CryptoMakoS3
import CryptoMakoShared
import CryptoMakoVault
import FileProvider
import Foundation
import OSLog
import SwiftUI

/// One vault: its connection settings, secrets, unlocked session, lock gate and
/// Finder location (File Provider domain). `VaultAppModel` owns a list of these.
///
/// Everything here is scoped to this vault: Lock writes only this vault's lock
/// file and disconnects only its domain; Unlock reads only its Keychain items.
@MainActor
final class VaultController: ObservableObject, Identifiable {
    enum Status: String, Equatable {
        case locked = "Locked"
        case connecting = "Connecting…"
        case unlocked = "Unlocked"
        case error = "Error"

        var color: Color {
            switch self {
            case .locked: return .secondary
            case .connecting: return .orange
            case .unlocked: return .green
            case .error: return .red
            }
        }

        var menuStatusColor: NSColor {
            switch self {
            case .locked: return .secondaryLabelColor
            case .connecting: return .systemOrange
            case .unlocked: return .systemGreen
            case .error: return .systemRed
            }
        }

        var statusItemIndicator: NSColor {
            switch self {
            case .locked: return .systemRed
            case .connecting: return .systemOrange
            case .unlocked: return .systemGreen
            case .error: return .systemRed
            }
        }

        var menuLabel: String { "Status: \(rawValue)" }
    }

    enum ListMode {
        case none
        case root
        case recursive
    }

    /// Pipeline lamp for the main window.
    enum StageLamp: Equatable {
        case off, pending, on, failed

        var color: Color {
            switch self {
            case .off: return Color.secondary.opacity(0.45)
            case .pending: return .orange
            case .on: return .green
            case .failed: return .red
            }
        }
    }

    /// The card's status pill.
    enum Pill: Equatable {
        case locked, unlocking, unlocked, mounted, offline, error

        var label: String {
            switch self {
            case .locked: return "Locked"
            case .unlocking: return "Unlocking…"
            case .unlocked: return "Unlocked"
            case .mounted: return "Mounted"
            case .offline: return "Offline"
            case .error: return "Error"
            }
        }

        var color: Color {
            switch self {
            case .locked: return .secondary
            case .unlocking: return .orange
            case .unlocked: return .blue
            case .mounted: return .green
            case .offline, .error: return .red
            }
        }
    }

    // MARK: Identity (persisted in vaults.json)

    let id: String
    let usesLegacyStorage: Bool
    let addedAt: Date
    @Published private(set) var name: String
    /// Custom "Name in Finder"; nil = "CryptoMako - <name>". See `finderDisplayName`.
    @Published private(set) var finderName: String?
    @Published var settings: VaultSettings
    @Published private(set) var domainIdentifier: String?
    /// "Remove from Mac when locked" (vaults.json profile, off by default).
    @Published var removeFromMacWhenLocked: Bool
    /// "Hide from Spotlight" (vaults.json profile, off by default). See SpotlightHiding.
    @Published var hideFromSpotlight: Bool

    let files: VaultStateFiles
    weak var app: VaultAppModel?

    var profile: VaultProfile {
        VaultProfile(
            id: id,
            name: name,
            settings: settings,
            domainIdentifier: domainIdentifier,
            usesLegacyStorage: usesLegacyStorage,
            addedAt: addedAt,
            removeFromMacWhenLocked: removeFromMacWhenLocked,
            finderName: finderName,
            hideFromSpotlight: hideFromSpotlight
        )
    }

    /// The File Provider domain displayName: what Finder shows under Locations.
    var finderDisplayName: String {
        VaultFinderName.effectiveFinderName(custom: finderName, vaultName: name)
    }

    /// The displayName this vault's domain is registered with: the Finder name, plus
    /// ".noindex" while "Hide from Spotlight" is on (Spotlight skips such folders).
    var domainDisplayName: String {
        SpotlightHiding.domainDisplayName(finderName: finderDisplayName, hidden: hideFromSpotlight)
    }

    // MARK: Session state

    @Published var secretKey = ""
    @Published var password = ""
    @Published var status: Status = .locked
    /// Sent each time this vault locks (the Share Vault window closes on it).
    let lockEvents = PassthroughSubject<Void, Never>()
    /// TCP reachability of settings.endpoint (S3). nil = not probed yet / local mode.
    @Published var endpointReachable: Bool? = nil
    @Published var connectivityBanner: String = ""
    @Published var detail = ""
    @Published var listingLines: [String] = []
    @Published var jti: String?
    @Published var busy = false
    @Published var isUnmounting = false
    @Published var sessionUser = ""
    @Published var sessionLocation = ""
    /// True when this vault's File Provider domain is registered and connected.
    @Published var isMounted = false
    /// Where Finder shows this vault (`~/Library/CloudStorage/CryptoMako-<name>`), when mounted.
    @Published var finderURL: URL?

    /// User wants an unlocked session (Unlock or auto-reconnect on launch); cleared by Lock.
    private var userWantsUnlocked = false
    private var connectivityTask: Task<Void, Never>?
    private var reconnectState = VaultReconnectState()
    private var unlockInFlight = false
    private var capabilityRefreshWatch: Task<Void, Never>?
    /// Wakes the File Provider every RemotePollPolicy.appKeepAlive while unlocked and
    /// mounted, so other devices' changes reach Finder even when fileproviderd has
    /// suspended the extension (the extension throttles and diffs; see RemoteChangeLedger).
    private var remoteChangePing: Task<Void, Never>?
    /// A "Remove from Mac when locked" lock is waiting for uploads or removing the domain.
    private(set) var lockRemovalInFlight = false

    /// Kept while unlocked so List / Backup / FUSE can use the session.
    private(set) var activeSession: VaultSession?
    private var activeStore: (any ObjectStore)?

    static let log = CMLog(category: "vault")

    init(profile: VaultProfile, app: VaultAppModel?) {
        self.id = profile.id
        self.usesLegacyStorage = profile.usesLegacyStorage
        self.addedAt = profile.addedAt
        self.name = profile.name
        self.finderName = profile.finderName
        self.settings = profile.settings
        self.domainIdentifier = profile.domainIdentifier
        self.removeFromMacWhenLocked = profile.removeFromMacWhenLocked
        self.hideFromSpotlight = profile.hideFromSpotlight
        self.files = profile.stateFiles()
        self.app = app
    }

    var bundledApp: Bool {
        Bundle.main.bundleURL.pathExtension == "app"
    }

    var isUnlocked: Bool { status == .unlocked }

    var pill: Pill {
        if status == .connecting { return .unlocking }
        if !settings.isLocal, endpointReachable == false { return .offline }
        if status == .error { return .error }
        if isUnlocked { return isMounted ? .mounted : .unlocked }
        return .locked
    }

    var listingText: String {
        if listingLines.isEmpty {
            return "No listing yet. Unlock or press List root / List recursive."
        }
        return listingLines.joined(separator: "\n")
    }

    var listingEntryCount: Int {
        Self.entryCount(listingLines)
    }

    private static func entryCount(_ lines: [String]) -> Int {
        lines.filter { line in
            !line.isEmpty
                && !line.hasPrefix("format=")
                && !line.hasPrefix("combo=")
                && !line.hasPrefix("root=")
                && !line.hasPrefix("jti=")
                && !line.hasPrefix("…")
        }.count
    }

    var storageLamp: StageLamp {
        if !settings.isLocal, endpointReachable == false { return .failed }
        if status == .connecting { return .pending }
        if status == .error && !isUnlocked { return .failed }
        if activeStore != nil || isUnlocked { return .on }
        if !settings.isLocal, endpointReachable == true { return .on }
        return .off
    }

    var vaultLamp: StageLamp {
        if status == .connecting { return .pending }
        if status == .error && !isUnlocked { return .failed }
        if isUnlocked { return .on }
        return .off
    }

    var finderLamp: StageLamp {
        if isMounted { return .on }
        if status == .error, detail.lowercased().contains("mount") { return .failed }
        return .off
    }

    /// What Lock means for Finder, shown next to the Lock button and after locking.
    static let lockFinderNote =
        "Lock disconnects this vault in Finder until you unlock. Files already downloaded stay on this Mac until you use Free up space."
    static let lockRemoveNote =
        "Leave no traces when locked is on: Lock waits for uploads, then erases this vault's downloaded files, Finder listings, caches and temporary files from this Mac. Nothing is deleted from the bucket. Unlock adds it back."

    // MARK: - Launch

    /// Launch bootstrap for this vault. The app marks every vault locked first.
    func bootstrap(autoUnlock: Bool) {
        VaultLockState.markLocked(at: files.lockState)
        secretKey = (try? CredentialStore.readSharedOrLocal(account: files.secretKeyAccount)) ?? ""
        password = (try? CredentialStore.readSharedOrLocal(account: files.passwordAccount)) ?? ""
        detail = bundledApp ? "Unlock — Finder mounts automatically." : "Running from swift run. Finder mount needs the signed .app."
        if autoUnlock && settings.autoReconnect {
            userWantsUnlocked = true
            if settings.isLocal {
                startConnectivityMonitor()
                Task { await self.attemptAutoUnlock(reason: "launch") }
            } else {
                // Probe reachability first so an offline launch does not park
                // unlockInFlight/busy on a long S3 request timeout.
                startConnectivityMonitor(autoUnlockOnInitialReachable: true)
            }
        } else {
            startConnectivityMonitor()
        }
    }

    /// Record the Finder domain 1.0.23 registered for the migrated vault (never overwrites).
    func adoptDomainIdentifier(_ id: String) {
        guard domainIdentifier == nil else { return }
        domainIdentifier = id
    }

    // MARK: - Persistence

    /// Save settings (vaults.json, plus legacy settings.json/poc.json for the
    /// migrated vault) and, optionally, secrets to this vault's Keychain items.
    func save(persistSecrets: Bool = true) {
        do {
            settings.normalizeForSave()
            try app?.persistProfiles()
            if persistSecrets {
                if !secretKey.isEmpty {
                    try CredentialStore.saveSharedOrLocal(secretKey, account: files.secretKeyAccount)
                }
                if !password.isEmpty {
                    try CredentialStore.saveSharedOrLocal(password, account: files.passwordAccount)
                }
            }
            detail = "Saved. Settings are plaintext JSON; secrets are in the Keychain."
        } catch {
            status = .error
            detail = "Save failed: \(error.localizedDescription)"
        }
    }

    func chooseLocalVault() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.message = "Select a Cryptomator vault directory (contains vault.cryptomator)."
        if panel.runModal() == .OK, let url = panel.url {
            settings.storageMode = .local
            settings.localVaultPath = url.path
        }
    }

    func resignFields() {
        NSApp.keyWindow?.makeFirstResponder(nil)
    }

    /// Delete this vault's Keychain items and app-group state files (Remove vault).
    func deleteStoredSecretsAndState() {
        for account in [files.secretKeyAccount, files.passwordAccount] {
            CredentialStore.delete(account: account, useAccessGroup: true)
            CredentialStore.delete(account: account, useAccessGroup: false)
        }
        for url in files.allFiles {
            try? FileManager.default.removeItem(at: url)
        }
    }

    // MARK: - Lock

    func lock() {
        lock(respectRemoveSetting: true)
    }

    /// Lock from a button or menu. With "Leave no traces when locked", ask first and list
    /// what will be erased (automatic locks — quit, sleep, launch clean-up — don't ask).
    func lockFromUser() {
        guard removeFromMacWhenLocked, bundledApp, LeaveNoTraces.Trigger.manual.asksToConfirm else {
            lock()
            return
        }
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "Lock “\(name)” and erase it from this Mac?"
        alert.informativeText = "This erases:\n"
            + LeaveNoTraces.erasedItems.map { "• " + $0 }.joined(separator: "\n")
            + "\n\nChanges still uploading are waited for first, never dropped. Nothing is deleted from the bucket.\n\n"
            + LeaveNoTraces.limitsNote
        alert.addButton(withTitle: "Lock and Erase")
        alert.addButton(withTitle: "Cancel")
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        lock()
    }

    /// `respectRemoveSetting: false` is for Remove Vault, which removes the domain itself.
    func lock(respectRemoveSetting: Bool) {
        if respectRemoveSetting, removeFromMacWhenLocked, bundledApp {
            Task { await self.lockRemovingFromMac(context: .lock) }
            return
        }
        lockSession()
        detail = "Locked. " + Self.lockFinderNote
        Task {
            // Disconnect (temporary), never remove: removing the domain deletes local
            // copies and any change that has not reached the vault yet.
            await self.disconnectFinder(waitForRemoteIdle: true)
        }
    }

    /// The non-Finder part of Lock: fail closed in the extension, stop work using the
    /// session, drop the session and the secrets kept in memory.
    private func lockSession() {
        userWantsUnlocked = false
        reconnectState.markLockedByUser()
        resignFields()
        // Tell the File Provider extension first: from here on it refuses to unlock,
        // list, decrypt, or upload this vault (fail closed) and drops any cached
        // session. Pending Finder uploads are refused, not lost — fileproviderd keeps
        // them and retries after Unlock reconnects the domain.
        VaultLockState.markLocked(at: files.lockState)
        // Stop Backup / rclone / FUSE that use this vault's session before dropping it.
        app?.vaultWillLock(self)
        let storeToClose = activeStore
        activeStore = nil
        activeSession = nil
        status = .locked
        lockEvents.send()
        jti = nil
        sessionUser = ""
        sessionLocation = ""
        listingLines = []
        // Do not keep secrets in memory while locked; Unlock reads the Keychain.
        secretKey = ""
        password = ""
        Task {
            let swept = FuseTempFiles.sweep()
            if swept > 0 {
                Self.log.info?.notice("lock: removed \(swept, privacy: .public) FUSE temp file(s)")
            }
            if let storeToClose, let s3 = storeToClose as? S3ObjectStore {
                try? await s3.shutdown()
            }
        }
    }

    // MARK: - Remove from Mac when locked

    enum LockRemovalContext {
        case lock
        case quit
        /// The Mac is going to sleep: no prompts, short wait.
        case sleep
        /// Launch cleanup of a vault that is already locked: no prompts.
        case launch
    }

    /// Lock with "Remove from Mac when locked": wait for uploads (ask if they don't finish),
    /// lock, then remove **only this vault's** domain so macOS deletes the downloaded copies
    /// and the listing. Changes that never uploaded are preserved by macOS, never dropped.
    @discardableResult
    func lockRemovingFromMac(context: LockRemovalContext) async -> LockRemovalOutcome {
        guard !lockRemovalInFlight else { return .cancelled }
        lockRemovalInFlight = true
        defer { lockRemovalInFlight = false }
        if isUnlocked {
            detail = "Locking — waiting for uploads to finish before removing \(name) from this Mac…"
        }
        let coordinator = LockRemovalCoordinator(
            waitForPendingUploads: { [weak self] in await self?.pendingChangesAfterWait(context: context) ?? 0 },
            askWhenPending: { [weak self] pending in
                await self?.askAboutPendingUploads(pending, context: context) ?? .cancelLock
            },
            lockSession: { [weak self] in
                await MainActor.run {
                    guard let self, self.status != .locked || self.activeSession != nil else { return }
                    self.lockSession()
                }
            },
            removeDomain: { [weak self] in try await self?.removeOwnDomainPreservingChanges() },
            clearCaches: { [weak self] in await self?.clearFinderCaches() }
        )
        let outcome = await coordinator.run()
        switch outcome {
        case .removed(let preserved):
            if let preserved {
                detail = "Locked and removed from this Mac. Changes that hadn't uploaded were kept in \(preserved.path)."
                if context != .launch { revealPreservedChanges(preserved) }
            } else {
                detail = "Locked and removed from this Mac. Unlock adds it back to Finder."
            }
        case .cancelled:
            detail = "Lock cancelled; \(name) is still unlocked and on this Mac."
        case .lockedKeepingOnMac:
            detail = "Locked without removing from this Mac. " + Self.lockFinderNote
            await disconnectFinder(waitForRemoteIdle: false)
        case .lockedRemovalFailed(let why):
            Self.log.error?.error("lock: removing the domain failed: \(LogRedaction.scrub(why), privacy: .public)")
            detail = "Locked, but removing \(name) from this Mac failed (\(why)). Finder is disconnected instead."
            await disconnectFinder(waitForRemoteIdle: false)
        }
        return outcome
    }

    /// 0 when nothing is pending. Bounded: waits for this vault's uploads, then a brief
    /// non-blocking grace period for fileproviderd to hand over any freshly-saved local edit.
    private func pendingChangesAfterWait(context: LockRemovalContext) async -> Int {
        // Once locked the extension refuses uploads, so waiting cannot help; removal
        // preserves whatever is dirty.
        guard isUnlocked else { return 0 }
        let trigger: LeaveNoTraces.Trigger = switch context {
        case .lock: .manual
        case .quit: .quit
        case .sleep: .sleep
        case .launch: .cleanup
        }
        let uploadWait = trigger.uploadWait
        let stabilizationWait = trigger.stabilizationWait
        let vaultID = id
        let result = await LockPendingUploads.waitAndResolve(
            stabilizationTimeout: stabilizationWait,
            waitForUploads: { [weak self] in
                await TransferMetrics.waitUntilIdle(vaultID: vaultID, timeoutSeconds: uploadWait, quietSeconds: 0.75) { [weak self] snap in
                    Task { @MainActor in
                        guard let self else { return }
                        let mine = snap.counters(forVault: self.id)
                        if mine.inFlight > 0 {
                            self.detail = "Locking — waiting for \(mine.inFlight) upload\(mine.inFlight == 1 ? "" : "s") before removing \(self.name) from this Mac…"
                        }
                    }
                }
            },
            inFlightCount: { TransferMetrics.load(vaultID: vaultID).inFlight },
            waitForStabilization: { [weak self] in
                guard let manager = await self?.ownDomainManager() else { return }
                do {
                    try await manager.waitForStabilization()
                } catch {
                    // Disconnected or unsupported: nothing more will sync; removal preserves dirty data.
                    Self.log.info?.notice("lock: waitForStabilization: \(LogRedaction.describe(error), privacy: .public)")
                }
            }
        )
        if result.stabilizationTimedOut && result.pendingCount == 0 {
            Self.log.info?.notice("lock: waitForStabilization timed out after \(Int(stabilizationWait), privacy: .public)s with 0 uploads in flight; proceeding with .preserveDirtyUserData")
        }
        return result.pendingCount
    }

    private func ownDomainManager() async -> NSFileProviderManager? {
        guard let domainID = domainIdentifier,
              let domains = try? await NSFileProviderManager.domains(),
              let mine = domains.first(where: { $0.identifier.rawValue == domainID }) else { return nil }
        return NSFileProviderManager(for: mine)
    }

    /// Whether this vault's domain is registered (connected or disconnected).
    func hasRegisteredDomain() async -> Bool {
        guard let domainID = domainIdentifier,
              let domains = try? await NSFileProviderManager.domains() else { return false }
        return domains.contains { $0.identifier.rawValue == domainID }
    }

    private func askAboutPendingUploads(_ pending: Int, context: LockRemovalContext) async -> LockRemovalChoice {
        // Sleep and launch clean-up can't ask: keep the changes on this Mac (they upload
        // after the next Unlock) and retry the clean-up on wake / next launch.
        if context == .launch || context == .sleep { return .lockKeepingOnMac }
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.alertStyle = .warning
        let changes = pending == 1 ? "1 change" : "\(pending) changes"
        alert.messageText = "\(changes) in “\(name)” haven't finished uploading"
        alert.informativeText = "“\(LeaveNoTraces.settingTitle)” erases this vault's files from this Mac. "
            + "Keep waiting for the uploads, or lock without removing (the changes stay on this Mac and upload after you unlock)."
        alert.addButton(withTitle: "Keep Waiting")
        alert.addButton(withTitle: context == .quit ? "Quit Without Removing" : "Lock Without Removing")
        alert.addButton(withTitle: context == .quit ? "Cancel Quit" : "Cancel Lock")
        switch alert.runModal() {
        case .alertFirstButtonReturn: return .wait
        case .alertSecondButtonReturn: return .lockKeepingOnMac
        default: return .cancelLock
        }
    }

    /// Removes only this vault's domain. `.preserveDirtyUserData`: macOS deletes downloaded
    /// copies and the listing but moves changes that never uploaded to the returned folder.
    private func removeOwnDomainPreservingChanges() async throws -> URL? {
        guard let domainID = domainIdentifier else { return nil }
        let domains = try await NSFileProviderManager.domains()
        var preserved: URL?
        var oldNames = [domainDisplayName]
        for d in domains where d.identifier.rawValue == domainID {
            oldNames.append(d.displayName)
            if let url = try await NSFileProviderManager.remove(d, mode: .preserveDirtyUserData) {
                preserved = url
            }
        }
        let kept = PreservedUserData.hasContent(at: preserved) ? preserved : nil
        if kept == nil {
            // Best effort: an empty CloudStorage folder nobody owns any more.
            let remaining = (try? await NSFileProviderManager.domains()) ?? []
            for n in Set(oldNames) { _ = Self.removeCloudStorageLeftover(named: n, registered: remaining) }
        }
        await refreshMountState()
        return kept
    }

    /// App-side caches for this vault: the session (decrypted names, directory-id index)
    /// is already dropped by lockSession; this removes the on-disk materialized-items list
    /// and capability-refresh state of the removed domain.
    private func clearFinderCaches() async {
        for url in files.finderCacheFiles + files.legacyFinderCacheFiles {
            try? FileManager.default.removeItem(at: url)
        }
        // Transfer history holds the last file names this vault moved.
        TransferMetrics.reset(vaultID: id)
        // Temp files that can hold vault data (age-gated while anything else transfers).
        let othersBusy = TransferMetrics.load().inFlight > 0
            || (app.map { a in a.vaults.contains { a.isBackupRunning(into: $0.id) } } ?? false)
        let swept = NoTracesTempFiles.sweep(othersBusy: othersBusy) + FuseTempFiles.sweep()
        if swept > 0 { Self.log.info?.notice("no traces: removed \(swept, privacy: .public) temp file(s)") }
        Self.resetQuickLookThumbnails()
        listingLines = []
        finderURL = nil
        capabilityRefreshWatch?.cancel()
        capabilityRefreshWatch = nil
        remoteChangePing?.cancel()
        remoteChangePing = nil
    }

    /// Quick Look keeps thumbnails of files it previewed in a per-user cache macOS owns;
    /// there is no per-file removal, so reset it (macOS rebuilds other files' thumbnails).
    private static func resetQuickLookThumbnails() {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/qlmanage")
        p.arguments = ["-r", "cache"]
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        do { try p.run() } catch {
            log.error?.error("no traces: qlmanage -r cache failed: \(LogRedaction.describe(error), privacy: .public)")
        }
    }

    private func revealPreservedChanges(_ url: URL) {
        let alert = NSAlert()
        alert.alertStyle = .informational
        alert.messageText = "Unuploaded changes from “\(name)” were kept"
        alert.informativeText = "macOS moved changes that hadn't reached the vault to:\n\(url.path)\n\nCopy them back into the vault after you unlock."
        alert.addButton(withTitle: "Show in Finder")
        alert.addButton(withTitle: "OK")
        if alert.runModal() == .alertFirstButtonReturn {
            NSWorkspace.shared.activateFileViewerSelecting([url])
        }
    }

    func onRemoveFromMacChanged() {
        save(persistSecrets: false)
    }

    /// "Hide from Spotlight" toggled: save, then re-register this vault's domain under
    /// the matching displayName (with or without ".noindex"). macOS renames the
    /// CloudStorage folder in place and keeps downloads and pending uploads.
    func onHideFromSpotlightChanged() {
        save(persistSecrets: false)
        Task { await applyDomainDisplayName(reason: "spotlight") }
    }

    /// Re-add this vault's registered domain when its displayName doesn't match the
    /// current Finder name and Spotlight setting. Deferred while uploads or a backup run;
    /// the next mount or unlock applies it.
    func applyDomainDisplayName(reason: String) async {
        guard bundledApp, let domain = domain(),
              let existing = try? await NSFileProviderManager.domains(),
              let mine = existing.first(where: { $0.identifier == domain.identifier }),
              mine.displayName != domainDisplayName
        else { return }
        if let why = finderRenameBlocker {
            Self.log.info?.notice("\(reason, privacy: .public): Finder keeps \(mine.displayName, privacy: .public) for now: \(why, privacy: .public)")
            detail = "Saved. Finder renames this vault's location when uploads finish; unlock or mount again later to apply it."
            return
        }
        do {
            try await NSFileProviderManager.add(domain)
            await refreshMountState()
            if reason == "spotlight" {
                detail = hideFromSpotlight
                    ? "Hidden from Spotlight. Finder → Locations → \(domainDisplayName)."
                    : "Shown in Spotlight again. Finder → Locations → \(domainDisplayName)."
            }
        } catch {
            Self.log.error?.error("\(reason, privacy: .public): re-adding the domain failed: \(LogRedaction.describe(error), privacy: .public)")
            if reason == "spotlight" {
                detail = "Saved, but Finder couldn't rename this vault's location: \(error.localizedDescription)"
            }
        }
    }

    /// Temporarily disconnect this vault's File Provider domain. Waits (bounded)
    /// for in-flight uploads first; the extension already refuses new work.
    func disconnectFinder(waitForRemoteIdle: Bool) async {
        guard bundledApp else { return }
        if waitForRemoteIdle {
            let drained = await TransferMetrics.waitUntilIdle(vaultID: id, timeoutSeconds: 45, quietSeconds: 0.75) { _ in }
            if !drained {
                Self.log.info?.notice("lock: uploads still in flight after 45s; disconnecting anyway (they resume after Unlock)")
            }
        }
        guard let domainID = domainIdentifier,
              let domains = try? await NSFileProviderManager.domains() else { return }
        var failures: [String] = []
        for domain in domains where domain.identifier.rawValue == domainID && !domain.isDisconnected {
            guard let manager = NSFileProviderManager(for: domain) else { continue }
            do {
                try await manager.disconnect(
                    reason: "\(name) is locked. Unlock it in CryptoMako to use these files.",
                    options: .temporary
                )
            } catch {
                failures.append(error.localizedDescription)
            }
        }
        if !failures.isEmpty {
            Self.log.error?.error("lock: Finder disconnect failed: \(LogRedaction.scrub(failures.joined(separator: "; ")), privacy: .public)")
            if status == .locked {
                detail = "Locked, but Finder did not disconnect (\(failures.joined(separator: "; "))). CryptoMako still refuses to open files until you unlock."
            }
        }
        await refreshMountState()
    }

    /// Reconnect this vault's domain if Lock disconnected it. True when reconnected.
    @discardableResult
    func reconnectFinderAfterUnlock() async -> Bool {
        guard bundledApp, isUnlocked, let domainID = domainIdentifier,
              let domains = try? await NSFileProviderManager.domains() else { return false }
        var reconnected = false
        for domain in domains where domain.identifier.rawValue == domainID && domain.isDisconnected {
            guard let manager = NSFileProviderManager(for: domain) else { continue }
            do {
                try await manager.reconnect()
                reconnected = true
            } catch {
                Self.log.error?.error("unlock: Finder reconnect failed: \(LogRedaction.describe(error), privacy: .public)")
            }
        }
        return reconnected
    }

    // MARK: - Unlock

    /// Refresh the listing using the already-unlocked session (no passphrase prompt).
    func refreshListing(listMode: ListMode) async {
        guard listMode == .root || listMode == .recursive else { return }
        guard let session = activeSession, status == .unlocked else {
            await unlock(listMode: listMode)
            return
        }
        busy = true
        defer { busy = false }
        do {
            let lines = try await Self.listing(session: session, listMode: listMode)
            listingLines = lines
            let entries = Self.entryCount(lines)
            detail = listMode == .root
                ? "Listed root — \(entries) vault entries."
                : "Listed recursively — \(entries) vault entries."
        } catch {
            detail = "List failed: \(error.localizedDescription)"
        }
    }

    private static func listing(session: VaultSession, listMode: ListMode) async throws -> [String] {
        var lines = [
            "format=\(session.config.format)",
            "combo=\(session.config.cipherCombo)",
            "root=\(session.rootCipherPrefix)",
            "jti=\(session.config.jti ?? "none")",
        ]
        switch listMode {
        case .none:
            break
        case .root:
            lines.append("")
            for node in try await session.list(dirId: "") {
                lines.append(node.cleartextName + (node.kind == .directory ? "/" : ""))
            }
        case .recursive:
            lines.append("")
            let rows = try await session.listRecursive(at: "/", maxEntries: 2_000)
            for (path, node) in rows {
                lines.append(path + (node.kind == .directory ? "/" : ""))
            }
            if rows.count >= 2_000 {
                lines.append("… truncated at 2000 entries")
            }
        }
        return lines
    }

    /// What Unlock still needs (from memory, else the Keychain).
    var unlockPrerequisites: UnlockPrerequisites {
        let pw = password.isEmpty ? ((try? CredentialStore.readSharedOrLocal(account: files.passwordAccount)) ?? "") : password
        var hasSecret = false
        if !settings.isLocal {
            let sk = secretKey.isEmpty ? ((try? CredentialStore.readSharedOrLocal(account: files.secretKeyAccount)) ?? "") : secretKey
            hasSecret = !sk.isEmpty
        }
        return UnlockPrerequisites(
            isLocal: settings.isLocal,
            connectionComplete: settings.isComplete,
            hasPassword: !pw.isEmpty,
            hasSecretKey: hasSecret
        )
    }

    /// True when the Keychain (or the form) has what Unlock needs.
    var hasSavedCredentials: Bool { unlockPrerequisites.isReady }

    /// Unlock with saved credentials; false when something must be typed first.
    @discardableResult
    func unlockFromMenu() async -> Bool {
        if secretKey.isEmpty {
            secretKey = (try? CredentialStore.readSharedOrLocal(account: files.secretKeyAccount)) ?? ""
        }
        if password.isEmpty {
            password = (try? CredentialStore.readSharedOrLocal(account: files.passwordAccount)) ?? ""
        }
        guard !password.isEmpty else {
            detail = "Vault password is required — enter it to unlock."
            return false
        }
        if !settings.isLocal && !settings.isComplete {
            detail = "Connection settings incomplete — edit the connection first."
            return false
        }
        if !settings.isLocal && secretKey.isEmpty {
            detail = UnlockPrerequisites.secretKeyMissingDetail
            return false
        }
        await unlock(listMode: .root)
        return status == .unlocked
    }

    func unlock(listMode: ListMode) async {
        if unlockInFlight {
            detail = "Unlock already in progress…"
            return
        }
        unlockInFlight = true
        busy = true
        defer {
            busy = false
            unlockInFlight = false
            if case .unlock(let reason) = reconnectState.consumePendingRetryIfReady(
                autoReconnect: settings.autoReconnect,
                userWantsUnlocked: userWantsUnlocked,
                isUnlocked: isUnlocked,
                isBusy: busy
            ) {
                Task { await self.attemptAutoUnlock(reason: reason) }
            }
        }
        let previousStatus = status
        status = .connecting

        if secretKey.isEmpty {
            secretKey = (try? CredentialStore.readSharedOrLocal(account: files.secretKeyAccount)) ?? ""
        }
        if password.isEmpty {
            password = (try? CredentialStore.readSharedOrLocal(account: files.passwordAccount)) ?? ""
        }
        guard !password.isEmpty else {
            status = previousStatus == .unlocked ? .unlocked : .locked
            detail = "Vault password is required."
            return
        }

        let snapshotSettings = settings
        let snapshotSecret = secretKey
        let snapshotPassword = password

        let store: any ObjectStore
        let location: VaultLocation
        if snapshotSettings.isLocal {
            store = DirectoryObjectStore(root: URL(fileURLWithPath: snapshotSettings.localVaultPath))
            location = VaultLocation.local(prefix: "")
        } else {
            guard snapshotSettings.isComplete, let endpoint = URL(string: snapshotSettings.endpoint) else {
                status = .error
                detail = snapshotSettings.s3EndpointProblem
                    ?? "Endpoint, bucket, and access key are required (or choose a local vault)."
                return
            }
            guard !snapshotSecret.isEmpty else {
                status = .error
                detail = "Secret key is required for S3."
                return
            }
            let netPrefs = AppPreferences.load()
            let proxyPassword = try? CredentialStore.readSharedOrLocal(
                account: AppIdentifiers.proxyPasswordAccount
            )
            do {
                store = try S3ObjectStore(
                    settings: S3Settings(
                        endpoint: endpoint,
                        region: snapshotSettings.region,
                        bucket: snapshotSettings.bucket,
                        accessKey: snapshotSettings.accessKey,
                        secretKey: snapshotSecret,
                        pathStyle: true
                    ),
                    configureSession: { netPrefs.applyProxy(to: $0, password: proxyPassword) }
                )
            } catch {
                status = .error
                detail = error.localizedDescription
                return
            }
            location = VaultLocation(
                endpoint: endpoint,
                region: snapshotSettings.region,
                bucket: snapshotSettings.bucket,
                prefix: snapshotSettings.prefix,
                accessKey: snapshotSettings.accessKey
            )
        }

        do {
            let session = try await VaultSession.unlock(
                location: location,
                passphrase: snapshotPassword,
                store: store
            )
            session.metricsVaultID = id

            // Finder domain = this vault's jti. Refuse a vault another card already holds.
            let newDomainID = session.config.jti.map { AppIdentifiers.domainIdentifier(jti: $0) }
            if let newDomainID, let other = app?.owner(ofDomainIdentifier: newDomainID, except: id) {
                if let s3 = store as? S3ObjectStore { try? await s3.shutdown() }
                status = previousStatus == .unlocked ? .unlocked : .error
                detail = "This is the same vault as “\(other.name)”. Each vault can be added once."
                return
            }

            let lines = try await Self.listing(session: session, listMode: listMode)

            let previousDomainID = domainIdentifier
            if let newDomainID, newDomainID != previousDomainID {
                domainIdentifier = newDomainID
                if let previousDomainID {
                    Self.log.info?.notice("unlock: vault id changed; previous Finder domain left disconnected")
                    Task { await Self.disconnect(domainID: previousDomainID, reason: "This Finder location belongs to a vault that is no longer configured here.") }
                }
            }
            do {
                // Record the domain identifier before the extension may serve (it
                // finds this vault by it), then the secrets.
                settings = snapshotSettings
                try app?.persistProfiles()
                if !snapshotSecret.isEmpty {
                    try CredentialStore.saveSharedOrLocal(snapshotSecret, account: files.secretKeyAccount)
                }
                if !snapshotPassword.isEmpty {
                    try CredentialStore.saveSharedOrLocal(snapshotPassword, account: files.passwordAccount)
                }
            } catch {
                detail = "Unlocked, but save failed: \(error.localizedDescription)"
            }

            resignFields()
            let previousStore = activeStore
            activeSession = session
            activeStore = store
            // Let the File Provider extension serve this vault again (new token).
            if VaultLockState.markUnlocked(at: files.lockState) == nil {
                Self.log.error?.error("unlock: could not write the app-group lock state; Finder stays locked")
            }
            if let previousStore, let s3 = previousStore as? S3ObjectStore {
                try? await s3.shutdown()
            }

            if snapshotSettings.isLocal {
                let n = URL(fileURLWithPath: snapshotSettings.localVaultPath).lastPathComponent
                sessionUser = n.isEmpty ? "local vault" : n
                sessionLocation = snapshotSettings.localVaultPath
            } else {
                sessionUser = snapshotSettings.accessKey
                let prefix = snapshotSettings.prefix.isEmpty ? "/" : snapshotSettings.prefix
                sessionLocation = "\(snapshotSettings.bucket)\(prefix.hasPrefix("/") ? "" : "/")\(prefix) @ \(snapshotSettings.endpoint)"
            }
            jti = session.config.jti
            listingLines = lines
            userWantsUnlocked = true
            status = .unlocked
            reconnectState.markUnlocked()
            if !settings.isLocal {
                endpointReachable = true
                connectivityBanner = ""
            }
            if !detail.hasPrefix("Unlocked, but save failed") {
                let base = snapshotSettings.isLocal ? "Unlock succeeded (local vault)" : "Unlock succeeded"
                detail = listMode == .none ? "\(base)." : "\(base) — \(Self.entryCount(lines)) vault entries listed."
            }
            app?.vaultDidUnlock(self)
            if bundledApp {
                Task { await self.mountAfterUnlock() }
            }
        } catch {
            if let s3 = store as? S3ObjectStore {
                try? await s3.shutdown()
            }
            if activeSession == nil {
                status = .error
                jti = nil
                sessionUser = ""
                sessionLocation = ""
                listingLines = []
            } else {
                status = .unlocked
            }
            // Plain language for S3 failures (403 AccessDenied, bad secret, missing bucket).
            detail = S3ErrorExplainer.humanReadable(error, bucket: snapshotSettings.storageMode == .s3 ? snapshotSettings.bucket : nil)
        }
    }

    private static func disconnect(domainID: String, reason: String) async {
        guard let domains = try? await NSFileProviderManager.domains() else { return }
        for d in domains where d.identifier.rawValue == domainID && !d.isDisconnected {
            try? await NSFileProviderManager(for: d)?.disconnect(reason: reason, options: .temporary)
        }
    }

    // MARK: - Finder (File Provider domain)

    func domain() -> NSFileProviderDomain? {
        guard let domainIdentifier else { return nil }
        return NSFileProviderDomain(
            identifier: NSFileProviderDomainIdentifier(domainIdentifier),
            displayName: domainDisplayName
        )
    }

    /// Default UX: an unlocked vault appears in Finder without an extra click.
    func mountAfterUnlock() async {
        guard bundledApp, isUnlocked else { return }
        await reconnectFinderAfterUnlock()
        await refreshMountState()
        if isMounted {
            await applyNameIfNeeded()
            await signalFinderRefresh()
            startCapabilityRefreshWatch()
            if !detail.lowercased().contains("mount") {
                detail = detail.hasSuffix(".") ? String(detail.dropLast()) + "; Finder mounted." : detail + " Finder mounted."
            }
            return
        }
        await mount()
    }

    /// Register (or reconnect) **this** vault's domain. Never touches other vaults'
    /// domains: each vault has its own Finder location.
    func mount() async {
        guard isUnlocked else {
            detail = "Unlock the vault before Mount in Finder."
            return
        }
        guard let domain = domain() else {
            detail = "No vault id (jti) yet — Unlock again, then Mount in Finder."
            return
        }
        busy = true
        defer { busy = false }
        do {
            let pluginNote = app?.ensureFileProviderExtensionEnabled() ?? ""
            let existing = (try? await NSFileProviderManager.domains()) ?? []
            if let mine = existing.first(where: { $0.identifier == domain.identifier }) {
                // A domain Lock disconnected may hold changes not yet uploaded:
                // reconnect it, never remove it.
                if mine.isDisconnected, let manager = NSFileProviderManager(for: mine) {
                    try await manager.reconnect()
                }
                if mine.displayName != domainDisplayName, finderRenameBlocker == nil {
                    try await NSFileProviderManager.add(domain)
                }
                detail = "Finder connected. Finder → Locations → \(finderDisplayName). (\(pluginNote))"
            } else {
                // Best-effort wipe of a stale folder this vault left behind (no domain owns it).
                _ = Self.removeCloudStorageLeftover(named: domainDisplayName, registered: existing)
                try await NSFileProviderManager.add(domain)
                detail = "Mounted. Finder → Locations → \(finderDisplayName). (\(pluginNote))"
            }
            isMounted = true
            await refreshMountState()
            await signalFinderRefresh()
            startCapabilityRefreshWatch()
        } catch {
            // Keep vault unlocked — mount is independent of the crypto session.
            detail = "Vault unlocked, but Finder mount failed: \(error.localizedDescription). Try Refresh Finder."
            await refreshMountState()
        }
    }

    /// Why Finder's name can't be changed right now (nil = it can). Same rule as Rename:
    /// never while uploads are in flight or a backup into this vault runs.
    var finderRenameBlocker: String? {
        if TransferMetrics.load(vaultID: id).inFlight > 0 {
            return "Wait until uploads finish (Remote idle), then rename."
        }
        if app?.isBackupRunning(into: id) == true {
            return "A backup into this vault is running. Rename when it finishes."
        }
        return nil
    }

    /// Re-add with the current Finder name when Finder still shows an old one (rename
    /// while locked, or the 1.2.6 upgrade to "CryptoMako - <name>"). Deferred while
    /// uploads or a backup run; the next mount or unlock applies it.
    private func applyNameIfNeeded() async {
        guard let domain = domain(),
              let existing = try? await NSFileProviderManager.domains(),
              let mine = existing.first(where: { $0.identifier == domain.identifier }),
              mine.displayName != domainDisplayName
        else { return }
        if let why = finderRenameBlocker {
            Self.log.info?.notice("rename: Finder keeps \(mine.displayName, privacy: .public) for now: \(why, privacy: .public)")
            return
        }
        do {
            try await NSFileProviderManager.add(domain)
            await refreshMountState()
        } catch {
            Self.log.error?.error("rename: re-adding the domain failed: \(LogRedaction.describe(error), privacy: .public)")
        }
    }

    /// Unmount → wipe leftover → remount so Finder re-lists the vault. Only this vault.
    func refreshFinderMount() async {
        guard isUnlocked else {
            detail = "Unlock before Refresh Finder."
            return
        }
        detail = "Refreshing Finder mount…"
        await removeDomain(cleanupLeftoverFolder: true, waitForRemoteIdle: false)
        try? await Task.sleep(nanoseconds: 400_000_000)
        await mount()
        if isMounted {
            detail = "Finder refreshed. Open \(finderDisplayName) under Locations — the remote listing should repopulate."
        }
    }

    /// Remove this vault's Finder location (after a bounded wait for uploads).
    func unmount() async {
        await removeDomain(cleanupLeftoverFolder: true, waitForRemoteIdle: true)
    }

    func removeDomain(cleanupLeftoverFolder: Bool, waitForRemoteIdle: Bool) async {
        guard !isUnmounting else { return }
        isUnmounting = true
        defer { isUnmounting = false }
        if waitForRemoteIdle {
            detail = "Unmounting — waiting briefly for remote uploads to quiet…"
            let drained = await TransferMetrics.waitUntilIdle(vaultID: id, timeoutSeconds: 45, quietSeconds: 0.75) { [weak self] snap in
                Task { @MainActor in
                    guard let self else { return }
                    let mine = snap.counters(forVault: self.id)
                    if mine.inFlight > 0 {
                        let n = mine.currentName.map { " — \($0)" } ?? ""
                        self.detail = "Waiting for \(mine.inFlight) remote upload\(mine.inFlight == 1 ? "" : "s")\(n)…"
                        self.app?.refreshTransfers()
                    }
                }
            }
            if !drained {
                let left = TransferMetrics.load(vaultID: id).inFlight
                detail = "Still \(left) remote upload\(left == 1 ? "" : "s") in flight; unmounting Finder anyway (uploads keep running)."
            }
        }
        var removed = false
        var errors: [String] = []
        var oldNames = [domainDisplayName]
        let domains = (try? await NSFileProviderManager.domains()) ?? []
        if let domainID = domainIdentifier {
            for d in domains where d.identifier.rawValue == domainID {
                oldNames.append(d.displayName)
                do {
                    try await NSFileProviderManager.remove(d)
                    removed = true
                    // The system forgot everything this domain listed: so does the
                    // remote-change ledger (a re-added domain starts from scratch).
                    if let url = files.remoteChanges { try? FileManager.default.removeItem(at: url) }
                } catch {
                    errors.append(error.localizedDescription)
                }
            }
        }
        var cleaned = false
        if cleanupLeftoverFolder {
            let remaining = (try? await NSFileProviderManager.domains()) ?? []
            for n in Set(oldNames) where Self.removeCloudStorageLeftover(named: n, registered: remaining) {
                cleaned = true
            }
        }
        await refreshMountState()
        if errors.isEmpty {
            detail = !removed && !cleaned
                ? "Unmounted (\(name) was not in Finder)."
                : "Unmounted \(name)\(cleaned ? "; removed local CloudStorage leftover" : "")."
            isMounted = false
        } else {
            detail = "Unmount issues: \(errors.joined(separator: "; "))"
        }
    }

    /// The CloudStorage folder macOS uses for a domain named `name`
    /// (`CryptoMako-<name with spaces removed>`, verified with CMProbe).
    nonisolated static func cloudStorageFolder(forName name: String) -> URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/CloudStorage", isDirectory: true)
            .appendingPathComponent("CryptoMako-\(name.replacingOccurrences(of: " ", with: ""))", isDirectory: true)
    }

    /// Best-effort delete of a leftover Finder folder **no registered domain uses**.
    @discardableResult
    static func removeCloudStorageLeftover(named name: String, registered: [NSFileProviderDomain]) -> Bool {
        let key = VaultFinderName.folderKey(name)
        if registered.contains(where: { VaultFinderName.folderKey($0.displayName) == key }) {
            return false
        }
        return removeFolderTree(cloudStorageFolder(forName: name))
    }

    static func removeFolderTree(_ url: URL) -> Bool {
        guard FileManager.default.fileExists(atPath: url.path) else { return false }
        // Corrupted domain `.Trash` (stale NFS / 65535 ghosts) makes Finder Move-to-Trash
        // fail with Error -36 before the extension runs: try it first.
        let trash = url.appendingPathComponent(".Trash", isDirectory: true)
        if FileManager.default.fileExists(atPath: trash.path) {
            try? FileManager.default.removeItem(at: trash)
            if FileManager.default.fileExists(atPath: trash.path) {
                let quarantine = url.appendingPathComponent(
                    ".Trash-stale-\(Int(Date().timeIntervalSince1970))",
                    isDirectory: true
                )
                try? FileManager.default.moveItem(at: trash, to: quarantine)
            }
        }
        do {
            try FileManager.default.removeItem(at: url)
            return true
        } catch {
            if let kids = try? FileManager.default.contentsOfDirectory(at: url, includingPropertiesForKeys: nil, options: []) {
                for child in kids { try? FileManager.default.removeItem(at: child) }
            }
            try? FileManager.default.removeItem(at: url)
            return !FileManager.default.fileExists(atPath: url.path)
        }
    }

    /// Reconcile the Finder lamp with registered domains.
    func refreshMountState(domains known: [NSFileProviderDomain]? = nil) async {
        let domains: [NSFileProviderDomain]
        if let known {
            domains = known
        } else {
            do {
                domains = try await NSFileProviderManager.domains()
            } catch {
                return
            }
        }
        guard let domainIdentifier else {
            isMounted = false
            finderURL = nil
            return
        }
        let mine = domains.first { $0.identifier.rawValue == domainIdentifier }
        isMounted = mine.map { !$0.isDisconnected } ?? false
        if isMounted, let mine, let manager = NSFileProviderManager(for: mine) {
            finderURL = try? await manager.getUserVisibleURL(for: .rootContainer)
        } else if !isMounted {
            finderURL = nil
        }
    }

    func showInFinder() async {
        if finderURL == nil { await refreshMountState() }
        guard let url = finderURL else {
            detail = "\(name) is not mounted in Finder."
            return
        }
        NSWorkspace.shared.open(url)
    }

    /// Backup/FUSE writes go through VaultSession, not the File Provider, so Finder
    /// keeps a stale listing until we poke the enumerator.
    func signalFinderRefresh() async {
        guard let domain = domain(), let manager = NSFileProviderManager(for: domain) else { return }
        try? await manager.signalEnumerator(for: .rootContainer)
        try? await manager.signalEnumerator(for: .workingSet)
    }

    // MARK: - Rename

    enum RenameResult: Equatable {
        /// Saved; Finder (if mounted) renamed in place.
        case renamed
        /// Refused before changing anything.
        case refused(String)
        /// Saved, but Finder kept the old name; re-creating the location would fix it.
        case finderKeptOldName(String)
    }

    /// Rename = re-add this vault's domain with the same identifier and a new
    /// displayName. macOS renames the CloudStorage folder in place and keeps the
    /// domain (same folder inode, downloads, pending changes; checked with CMProbe).
    /// Refused while uploads are in flight or a backup into this vault is running.
    func rename(to raw: String) async -> RenameResult {
        let newName = VaultFinderName.normalize(raw)
        if let problem = VaultFinderName.problem(newName, others: app?.otherVaultNames(except: id) ?? []) {
            return .refused(problem.description)
        }
        return await applyNames(name: newName, finderName: finderName)
    }

    /// Set the optional "Name in Finder" (empty = "CryptoMako - <vault name>").
    /// Same in-place domain rename as Rename.
    func setFinderName(_ raw: String) async -> RenameResult {
        if let problem = VaultFinderName.finderNameProblem(raw, others: app?.otherFinderNames(except: id) ?? []) {
            return .refused(problem.description)
        }
        return await applyNames(name: name, finderName: VaultFinderName.storedFinderName(raw))
    }

    private func applyNames(name newName: String, finderName newFinderName: String?) async -> RenameResult {
        if newName == name && newFinderName == finderName { return .renamed }
        let oldName = name
        let oldFinderName = finderName
        let oldShown = finderDisplayName
        let newShown = newFinderName ?? VaultFinderName.defaultFinderName(forVaultName: newName)
        let finderChanges = newShown != oldShown
        if finderChanges {
            if let problem = VaultFinderName.finderNameProblem(newShown, others: app?.otherFinderNames(except: id) ?? []) {
                return .refused("Finder would show “\(newShown)”: \(problem.description)")
            }
            if let why = finderRenameBlocker { return .refused(why) }
        }
        name = newName
        finderName = newFinderName
        do {
            try app?.persistProfiles()
        } catch {
            name = oldName
            finderName = oldFinderName
            return .refused("Could not save the name: \(error.localizedDescription)")
        }
        let what = newName == oldName ? "Finder name set to \(newShown)" : "Renamed to \(newName)"
        guard finderChanges else {
            detail = "\(what). Finder still shows \(newShown)."
            return .renamed
        }
        guard bundledApp, let domain = domain(),
              let existing = try? await NSFileProviderManager.domains(),
              existing.contains(where: { $0.identifier == domain.identifier })
        else {
            detail = "\(what). Finder shows \(newShown) when the vault is mounted."
            return .renamed
        }
        do {
            try await NSFileProviderManager.add(domain)
            await refreshMountState()
            detail = "\(what). Finder → Locations → \(newShown)."
            return .renamed
        } catch {
            Self.log.error?.error("rename: re-adding the domain failed: \(LogRedaction.describe(error), privacy: .public)")
            detail = "\(what), but Finder still shows \(oldShown)."
            return .finderKeptOldName(error.localizedDescription)
        }
    }

    /// Fallback when Finder refused the in-place rename: remove and re-add the
    /// location. Only when nothing is uploading; downloaded copies download again.
    func recreateFinderLocation() async -> String? {
        if TransferMetrics.load(vaultID: id).inFlight > 0 {
            return "Uploads are still in flight. Wait until Remote idle, then try again."
        }
        await removeDomain(cleanupLeftoverFolder: false, waitForRemoteIdle: true)
        if TransferMetrics.load(vaultID: id).inFlight > 0 {
            return "Uploads started again while re-creating; mount the vault once they finish."
        }
        if isUnlocked { await mount() }
        return nil
    }

    // MARK: - Delete root item

    /// Permanently delete a top-level vault item by cleartext name (recursive).
    func deleteRootItem(named rawName: String) async {
        let trimmed = rawName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            detail = "Enter a root folder or file name to delete."
            return
        }
        guard let session = activeSession, isUnlocked else {
            detail = "Unlock the vault before deleting."
            return
        }
        busy = true
        defer { busy = false }
        detail = "Deleting \(trimmed) from vault (remote)…"
        do {
            let kids = try await session.list(dirId: "")
            guard let node = kids.first(where: { $0.cleartextName == trimmed }) else {
                detail = "No root item named \(trimmed)."
                return
            }
            final class Counter: @unchecked Sendable {
                private let lock = NSLock()
                private var value = 0
                @discardableResult func inc() -> Int {
                    lock.lock(); defer { lock.unlock() }
                    value += 1
                    return value
                }
                var current: Int { lock.lock(); defer { lock.unlock() }; return value }
            }
            let counter = Counter()
            try await session.deleteNode(node, recursive: true) { [trimmed] in
                let n = counter.inc()
                if n == 1 || n % 25 == 0 {
                    Task { @MainActor in
                        self.detail = "Deleting \(trimmed)… \(n) remote objects removed"
                    }
                }
            }
            detail = "Deleted \(trimmed) (\(counter.current) remote objects). Refresh Finder or List root."
            await refreshListing(listMode: .root)
            await signalFinderRefresh()
        } catch {
            detail = "Delete failed: \(error.localizedDescription)"
        }
    }

    // MARK: - Free up space / Finder permissions

    func freeUpSpace(folder: URL?, policy: AutoEvictionPolicy? = nil, label: String? = nil) {
        guard isUnlocked, let session = activeSession else {
            detail = "Unlock the vault before Free up space."
            return
        }
        guard isMounted, let domain = domain() else {
            detail = "Mount \(name) in Finder before Free up space."
            return
        }
        guard let reclaimer = app?.spaceReclaimer else { return }
        let n = label ?? (folder.map { "Free up space in \($0.lastPathComponent)" } ?? "Free up space in \(name)")
        reclaimer.run(folder: folder, policy: policy, domain: domain, session: session, label: n)
    }

    func chooseFolderAndFreeUpSpace() async {
        if finderURL == nil { await refreshMountState() }
        guard let root = finderURL else {
            detail = "Mount \(name) in Finder before Free up space."
            return
        }
        let panel = NSOpenPanel()
        panel.title = "Free up space"
        panel.message = "Choose a folder in \(name). Downloaded files in it become online-only; nothing is deleted from the vault."
        panel.prompt = "Free up space"
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.directoryURL = root
        guard panel.runModal() == .OK, let url = panel.url else { return }
        freeUpSpace(folder: url)
    }

    // MARK: - Vault key backup

    /// Result shown by the card / menu after "Back up vault key…".
    enum KeyBackupResult: Equatable {
        case saved(URL)
        case failed(String)
    }

    /// Copies masterkey.cryptomator + vault.cryptomator (still passphrase-wrapped,
    /// never decrypted) into a new folder the user picks. Works locked or unlocked;
    /// it needs only the saved S3 credentials, never the vault passphrase.
    func backUpVaultKey() async -> KeyBackupResult? {
        let panel = NSOpenPanel()
        panel.title = "Back up vault key"
        panel.message = "Choose where to save the key files of \(name). A new folder is created there."
        panel.prompt = "Back Up Here"
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.directoryURL = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first
        guard panel.runModal() == .OK, let parent = panel.url else { return nil }

        let snapshot = settings
        var temporary: S3ObjectStore?
        defer {
            if let temporary { Task { try? await temporary.shutdown() } }
        }
        let store: any ObjectStore
        let location: VaultLocation
        if snapshot.isLocal {
            store = DirectoryObjectStore(root: URL(fileURLWithPath: snapshot.localVaultPath))
            location = VaultLocation.local(prefix: "")
        } else {
            guard snapshot.isComplete, let endpoint = URL(string: snapshot.endpoint) else {
                return .failed(snapshot.s3EndpointProblem ?? "Endpoint, bucket and access key are required.")
            }
            location = VaultLocation(
                endpoint: endpoint,
                region: snapshot.region,
                bucket: snapshot.bucket,
                prefix: snapshot.prefix,
                accessKey: snapshot.accessKey
            )
            if let activeStore {
                store = activeStore
            } else {
                guard !secretKey.isEmpty else {
                    return .failed("The S3 secret key is not saved for \(name). Unlock once, then try again.")
                }
                let netPrefs = AppPreferences.load()
                let proxyPassword = try? CredentialStore.readSharedOrLocal(account: AppIdentifiers.proxyPasswordAccount)
                do {
                    let s3 = try S3ObjectStore(
                        settings: S3Settings(
                            endpoint: endpoint,
                            region: snapshot.region,
                            bucket: snapshot.bucket,
                            accessKey: snapshot.accessKey,
                            secretKey: secretKey,
                            pathStyle: true
                        ),
                        configureSession: { netPrefs.applyProxy(to: $0, password: proxyPassword) }
                    )
                    temporary = s3
                    store = s3
                } catch {
                    return .failed(error.localizedDescription)
                }
            }
        }
        do {
            let folder = try await VaultKeyBackup.write(store: store, location: location, vaultName: name, into: parent)
            Self.log.info?.notice("key backup: saved for vault \(self.id, privacy: .public)")
            detail = "Saved the vault key files of \(name) to \(folder.lastPathComponent)."
            return .saved(folder)
        } catch {
            Self.log.error?.error("key backup failed: \(LogRedaction.describe(error), privacy: .public)")
            return .failed(error.localizedDescription)
        }
    }

    /// Shows the outcome with the "useless without the passphrase" note.
    static func presentKeyBackupResult(_ result: KeyBackupResult, vaultName: String) {
        let alert = NSAlert()
        switch result {
        case .saved(let folder):
            alert.messageText = "Saved the vault key of \(vaultName)"
            alert.informativeText = "\(folder.path)\n\n" + VaultKeyBackup.explanation
            alert.addButton(withTitle: "OK")
            alert.addButton(withTitle: "Show in Finder")
            if alert.runModal() == .alertSecondButtonReturn {
                NSWorkspace.shared.activateFileViewerSelecting([folder])
            }
        case .failed(let message):
            alert.alertStyle = .warning
            alert.messageText = "Could not back up the vault key of \(vaultName)"
            alert.informativeText = message
            alert.runModal()
        }
    }

    func backUpVaultKeyAndReport() async {
        if let result = await backUpVaultKey() {
            Self.presentKeyBackupResult(result, vaultName: name)
        }
    }

    func requestFinderCapabilityRefresh() async {
        guard isUnlocked, isMounted, let domain = domain() else {
            detail = "Unlock and mount the vault before refreshing Finder permissions."
            return
        }
        let before = CapabilityRefreshState.load(from: files.capabilityRefresh)
        detail = "Refreshing Finder permissions: scanning downloaded files… Previous result: \(Self.describe(before))"
        let scan = await FinderPermissionScanner.run(domain: domain, files: files)
        let st = CapabilityRefreshState.load(from: files.capabilityRefresh)
        detail = "Finder permissions refresh #\(st.requestedGeneration): \(scan). The Finder extension applies it in the background; Remove Download appears within a few minutes. Previous result: \(Self.describe(before))"
        startCapabilityRefreshWatch()
    }

    static func describe(_ s: CapabilityRefreshState) -> String {
        var t = s.lastStatus ?? "never ran"
        if let at = s.lastStatusAt { t += " (\(at.formatted(date: .abbreviated, time: .shortened)))" }
        return t
    }

    var finderPermissionsStatus: String {
        let s = CapabilityRefreshState.load(from: files.capabilityRefresh)
        let needed = s.needsRefresh(revision: FileProviderCapabilitySets.metadataRevision)
        return (needed ? "pending — " : "") + Self.describe(s)
    }

    /// After mount: scan once if needed and nudge the working set every 5 minutes
    /// (up to 2 hours) until the extension records completion. Metadata-only.
    func startRemoteChangePing() {
        remoteChangePing?.cancel()
        remoteChangePing = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: UInt64(RemotePollPolicy.appKeepAlive * 1_000_000_000))
                if Task.isCancelled { return }
                guard let self else { return }
                guard let domain = await MainActor.run(body: { self.isUnlocked && self.isMounted ? self.domain() : nil }),
                      let manager = NSFileProviderManager(for: domain)
                else { continue }
                try? await manager.signalEnumerator(for: .workingSet)
            }
        }
    }

    func startCapabilityRefreshWatch() {
        startRemoteChangePing()
        capabilityRefreshWatch?.cancel()
        let files = self.files
        capabilityRefreshWatch = Task { [weak self] in
            guard let self else { return }
            let revision = FileProviderCapabilitySets.metadataRevision
            let st = CapabilityRefreshState.load(from: files.capabilityRefresh)
            if st.needsRefresh(revision: revision) || st.needsAppScan(revision: revision),
               st.needsAppScan(revision: revision) || AppMaterializedList.load(from: files.capabilityItems) == nil,
               let domain = await MainActor.run(body: { self.domain() }) {
                _ = await FinderPermissionScanner.run(domain: domain, files: files)
            }
            for _ in 0..<24 {
                try? await Task.sleep(nanoseconds: 300_000_000_000)
                if Task.isCancelled { return }
                guard CapabilityRefreshState.load(from: files.capabilityRefresh).needsRefresh(revision: revision) else { return }
                guard await MainActor.run(body: { self.isUnlocked && self.isMounted }) else { continue }
                await self.signalFinderRefresh()
            }
        }
    }

    // MARK: - Connectivity + auto-reconnect

    func onAutoReconnectChanged() {
        save(persistSecrets: false)
        if settings.autoReconnect {
            userWantsUnlocked = true
            Task { await attemptAutoUnlock(reason: "preference") }
        }
        startConnectivityMonitor()
    }

    func startConnectivityMonitor(autoUnlockOnInitialReachable: Bool = false) {
        connectivityTask?.cancel()
        reconnectState.initialAutoUnlockPending = autoUnlockOnInitialReachable
        connectivityTask = Task { [weak self] in
            while !Task.isCancelled {
                guard let self else { return }
                await self.probeEndpointOnce()
                try? await Task.sleep(nanoseconds: 20_000_000_000)
            }
        }
    }

    func stopBackgroundWork() {
        connectivityTask?.cancel()
        connectivityTask = nil
        capabilityRefreshWatch?.cancel()
        capabilityRefreshWatch = nil
        remoteChangePing?.cancel()
        remoteChangePing = nil
    }

    private func probeEndpointOnce() async {
        if settings.isLocal {
            if endpointReachable != nil || !connectivityBanner.isEmpty {
                endpointReachable = nil
                connectivityBanner = ""
            }
            reconnectState.resetForLocalMode()
            return
        }
        let endpoint = settings.endpoint.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !endpoint.isEmpty, URL(string: endpoint) != nil else {
            endpointReachable = nil
            return
        }
        let ok = await S3EndpointProbe.isReachable(endpointURLString: endpoint)
        let previous = reconnectState.lastReachable
        endpointReachable = ok
        let action = reconnectState.recordProbe(
            reachable: ok,
            autoReconnect: settings.autoReconnect,
            userWantsUnlocked: userWantsUnlocked,
            isUnlocked: isUnlocked,
            isBusy: busy
        )
        if ok {
            if previous == false {
                connectivityBanner = ""
                detail = "S3 endpoint reachable again."
            } else if connectivityBanner.lowercased().contains("no connectivity") {
                connectivityBanner = ""
            }
            if case .unlock(let reason) = action {
                await attemptAutoUnlock(reason: reason)
            }
        } else {
            let host = URL(string: endpoint)?.host ?? endpoint
            let message = "No connectivity to \(host). Check VPN or internet."
            connectivityBanner = message
            if previous != false {
                detail = message
            }
        }
    }

    private func attemptAutoUnlock(reason: String) async {
        guard settings.autoReconnect, userWantsUnlocked, !isUnlocked, !busy else { return }
        if !settings.isLocal, endpointReachable == false { return }
        detail = reason == "reconnect" ? "Reconnecting to vault…" : "Automatic unlock…"
        _ = await unlockFromMenu()
    }
}
