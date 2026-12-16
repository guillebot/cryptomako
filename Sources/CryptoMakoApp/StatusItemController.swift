import AppKit
import CryptoMakoShared
import Combine
import SwiftUI

/// Menu-bar (status item) presence for CryptoMako.
@MainActor
final class StatusItemController: NSObject, NSMenuDelegate {
    private let model: VaultAppModel
    private var statusItem: NSStatusItem?
    private var cancellables = Set<AnyCancellable>()
    private var showWindowHandler: () -> Void

    /// Last structural snapshot — full NSMenu rebuild only when these change
    /// (or when the menu is about to open). Sync counter ticks update chrome only.
    private struct VaultRow: Equatable {
        var id: String
        var name: String
        var status: VaultController.Status
        var mounted: Bool
        var busy: Bool
    }

    private struct MenuStructure: Equatable {
        var vaultStatus: VaultAppModel.Status
        var detailShown: Bool
        var isUnlocked: Bool
        var busy: Bool
        var syncRunning: Bool
        var transferInFlight: Int
        var transferFailed: Int
        var vaults: [VaultRow]
    }

    private var lastStructure: MenuStructure?

    init(model: VaultAppModel, showWindow: @escaping () -> Void) {
        self.model = model
        self.showWindowHandler = showWindow
        super.init()
    }

    func install() {
        guard statusItem == nil else { return }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = item.button {
            button.imagePosition = .imageLeft
            button.toolTip = "CryptoMako"
            button.setAccessibilityTitle("CryptoMako")
        }
        statusItem = item
        rebuildMenu()

        // Vault model: structural changes (unlock/lock/status) need a full rebuild;
        // transfer ticks only need tooltip / indicator refresh.
        model.objectWillChange
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in
                self?.handleModelChange()
            }
            .store(in: &cancellables)
        // BackupSyncEngine is a separate ObservableObject; without this the menu
        // never learns Sync started/stopped and Cancel Sync would not appear.
        // progressEpoch / counter publishes must NOT rebuild the full NSMenu.
        model.backupSync.objectWillChange
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in
                self?.handleSyncChange()
            }
            .store(in: &cancellables)

        DistributedNotificationCenter.default.addObserver(
            forName: NSNotification.Name("AppleInterfaceThemeChangedNotification"),
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                self?.updateStatusItemImage()
            }
        }
    }

    /// The single vault when there is exactly one (menu keeps the 1.0.23 layout).
    private var soleVault: VaultController? {
        model.vaults.count == 1 ? model.vaults.first : nil
    }

    private func currentStructure() -> MenuStructure {
        let status = model.aggregateStatus
        let detail = soleVault?.detail ?? ""
        let showDetail = !detail.isEmpty && (status == .error || status == .connecting)
        return MenuStructure(
            vaultStatus: status,
            detailShown: showDetail,
            isUnlocked: model.anyUnlocked,
            busy: model.anyBusy,
            syncRunning: model.backupSync.isRunning,
            transferInFlight: model.transfer.inFlight,
            transferFailed: model.transfer.failedPuts,
            vaults: model.vaults.map {
                VaultRow(id: $0.id, name: $0.name, status: $0.status, mounted: $0.isMounted, busy: $0.busy)
            }
        )
    }

    private func handleModelChange() {
        let structure = currentStructure()
        if structure != lastStructure {
            rebuildMenu()
        } else {
            updateChrome()
        }
    }

    private func handleSyncChange() {
        let structure = currentStructure()
        if structure.syncRunning != lastStructure?.syncRunning {
            rebuildMenu()
        } else {
            // Walk/Put/progressEpoch ticks — tooltip + lamp only.
            updateChrome()
        }
    }

    /// Cheap status-item updates that avoid tearing down NSMenu on every Sync tick.
    private func updateChrome() {
        guard let statusItem else { return }
        let xfer = model.transfer
        let sync = model.backupSync
        var tip = xfer.tooltip
        if let sole = soleVault {
            tip += "\n\nVault: \(sole.status.rawValue)"
        } else {
            tip += "\n"
            for v in model.vaults {
                tip += "\n\(v.name): \(v.pill.label)"
            }
        }
        if sync.isRunning {
            let phase = sync.phaseLabel.isEmpty ? "Syncing" : sync.phaseLabel
            tip += "\nBackup Sync: \(phase) · \(sync.progressPercentLabel)"
            if sync.walkFinished {
                tip += "\nUploaded \(sync.filesUploaded)/\(max(sync.filesToUpload, sync.filesUploaded)) files"
            } else {
                tip += "\nDiscovered \(sync.filesDiscovered.formatted()) files (tree total so far)"
            }
            if !sync.remainingLabel.isEmpty {
                tip += "\n\(sync.remainingLabel)"
            }
            tip += "\n\(sync.counterBreakdown)"
        } else if !model.backupSources.isEmpty {
            // Most recent successful per-source completion (same stamp as Backup rows).
            if let latest = model.backupSources.compactMap(\.lastFullSyncAt).max() {
                tip += "\nLast sync \(LastSyncFormatting.absoluteAndRelative(latest))"
            } else {
                tip += "\nNever synced"
            }
        }
        statusItem.button?.toolTip = tip
        updateStatusItemImage()
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        // Populate in place right before open so transfer lines / Cancel stay
        // fresh without paying full rebuild cost on every Sync counter tick.
        populateMenu(menu)
        lastStructure = currentStructure()
        updateChrome()
    }

    func rebuildMenu() {
        guard let statusItem else { return }
        let menu = statusItem.menu ?? NSMenu()
        menu.autoenablesItems = false
        menu.delegate = self
        populateMenu(menu)
        statusItem.menu = menu
        lastStructure = currentStructure()
        updateChrome()
    }

    private func populateMenu(_ menu: NSMenu) {
        menu.removeAllItems()

        let aggregate = model.aggregateStatus
        let statusItemMenu = NSMenuItem()
        let statusText: String
        if soleVault != nil || model.vaults.isEmpty {
            statusText = aggregate.menuLabel
        } else {
            let unlocked = model.vaults.filter(\.isUnlocked).count
            statusText = "\(model.vaults.count) vaults · \(unlocked) unlocked"
        }
        statusItemMenu.attributedTitle = NSAttributedString(
            string: statusText,
            attributes: [
                .foregroundColor: aggregate.menuStatusColor,
                .font: NSFont.menuFont(ofSize: 0),
            ]
        )
        // Keep enabled so AppKit does not wash out the attributed color; nil action = non-interactive.
        statusItemMenu.isEnabled = true
        statusItemMenu.action = nil
        menu.addItem(statusItemMenu)

        if let sole = soleVault, !sole.detail.isEmpty, sole.status == .error || sole.status == .connecting {
            let detailItem = NSMenuItem(
                title: truncate(sole.detail, limit: 64),
                action: nil,
                keyEquivalent: ""
            )
            detailItem.isEnabled = false
            menu.addItem(detailItem)
        }

        menu.addItem(.separator())

        let showItem = NSMenuItem(
            title: "Open CryptoMako…",
            action: #selector(showWindow(_:)),
            keyEquivalent: "o"
        )
        showItem.keyEquivalentModifierMask = [.command]
        showItem.target = self
        menu.addItem(showItem)

        if model.backupSync.isRunning {
            let cancelSync = NSMenuItem(
                title: "Cancel Backup Sync",
                action: #selector(cancelBackupSync(_:)),
                keyEquivalent: "."
            )
            cancelSync.keyEquivalentModifierMask = [.command]
            cancelSync.target = self
            menu.addItem(cancelSync)
        }

        menu.addItem(.separator())

        // Finder storage actions live here too: the app usually runs as a menu-bar
        // accessory with its window closed, so the Vault tab's "Finder" pull-down
        // was easy to miss (1.0.19 report: "can't see the menu item anywhere").
        if let sole = soleVault {
            let finderItem = NSMenuItem(title: "Finder", action: nil, keyEquivalent: "")
            finderItem.submenu = finderSubmenu(for: sole, title: "Finder")
            menu.addItem(finderItem)
            menu.addItem(actionItem("Back Up Vault Key…", #selector(backUpVaultKey(_:)), vault: sole, enabled: !sole.busy))
        } else {
            for vault in model.vaults {
                let busy = model.transfer.counters(forVault: vault.id).inFlight
                let uploading = busy > 0 ? " · ↑\(busy)" : ""
                let item = NSMenuItem(title: "\(vault.name) — \(vault.pill.label)\(uploading)", action: nil, keyEquivalent: "")
                item.submenu = vaultSubmenu(for: vault)
                menu.addItem(item)
            }
        }

        menu.addItem(.separator())

        let aboutItem = NSMenuItem(
            title: "About CryptoMako",
            action: #selector(showAbout(_:)),
            keyEquivalent: ""
        )
        aboutItem.target = self
        menu.addItem(aboutItem)

        let updatesItem = NSMenuItem(
            title: "Check for Updates…",
            action: #selector(checkUpdates(_:)),
            keyEquivalent: ""
        )
        updatesItem.target = self
        menu.addItem(updatesItem)

        menu.addItem(.separator())

        // Transfer summary in the menu (remote commits only).
        let xfer = model.transfer
        menu.addItem(.separator())
        let xferHeader = NSMenuItem(title: model.vaults.count > 1 ? "Remote transfers (all vaults)" : "Remote transfers", action: nil, keyEquivalent: "")
        xferHeader.isEnabled = false
        menu.addItem(xferHeader)
        let liveRate = xfer.liveUploadBytesPerSecond()
        let bandwidthLine = liveRate > 0
            ? "Bandwidth: \(TransferSnapshot.formatRate(liveRate))"
            : "Bandwidth: —"
        for line in [
            xfer.inFlight > 0
                ? "In flight: \(xfer.inFlight)\(xfer.currentName.map { " — \($0)" } ?? "")"
                : "In flight: 0",
            "Uploaded: \(xfer.completedPuts) files (\(TransferSnapshot.formatBytes(xfer.bytesUploaded)))",
            bandwidthLine,
            xfer.failedPuts > 0 ? "Failed: \(xfer.failedPuts)" : nil,
        ].compactMap({ $0 }) {
            let item = NSMenuItem(title: truncate(line, limit: 72), action: nil, keyEquivalent: "")
            item.isEnabled = false
            menu.addItem(item)
        }

        menu.addItem(.separator())

        if let sole = soleVault {
            if sole.isUnlocked {
                menu.addItem(actionItem("Lock", #selector(lockVault(_:)), vault: sole, enabled: !sole.busy))
            } else {
                menu.addItem(actionItem("Unlock", #selector(unlockVault(_:)), vault: sole, enabled: !sole.busy))
            }
        } else if !model.vaults.isEmpty {
            if model.anyUnlocked {
                let lockAll = NSMenuItem(title: "Lock All", action: #selector(lockAll(_:)), keyEquivalent: "")
                lockAll.target = self
                menu.addItem(lockAll)
            }
            if model.vaults.contains(where: { !$0.isUnlocked }) {
                let unlockAll = NSMenuItem(title: "Unlock All", action: #selector(unlockAll(_:)), keyEquivalent: "")
                unlockAll.target = self
                unlockAll.isEnabled = !model.anyBusy
                menu.addItem(unlockAll)
            }
        }

        let quitItem = NSMenuItem(
            title: "Quit CryptoMako",
            action: #selector(quitApp(_:)),
            keyEquivalent: "q"
        )
        quitItem.keyEquivalentModifierMask = [.command]
        quitItem.target = self
        menu.addItem(quitItem)
    }

    private func updateStatusItemImage() {
        statusItem?.button?.image = BrandIcon.statusBarImage(
            indicatorColor: model.aggregateStatus.statusItemIndicator
        )
    }

    private func actionItem(_ title: String, _ sel: Selector, vault: VaultController, enabled: Bool = true) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: sel, keyEquivalent: "")
        item.target = self
        item.representedObject = vault.id
        item.isEnabled = enabled
        return item
    }

    /// Free up space / permissions for one vault (the 1.0.23 "Finder" submenu).
    private func finderSubmenu(for vault: VaultController, title: String) -> NSMenu {
        let finderMenu = NSMenu(title: title)
        finderMenu.autoenablesItems = false
        let canAct = vault.isUnlocked && vault.isMounted
        for (t, sel) in [
            ("Free Up Space (Whole Vault)", #selector(freeUpSpaceAll(_:))),
            ("Free Up Space in Folder…", #selector(freeUpSpaceFolder(_:))),
            ("Refresh Finder Permissions (Remove Download)", #selector(refreshFinderPermissions(_:))),
        ] {
            finderMenu.addItem(actionItem(t, sel, vault: vault, enabled: canAct))
        }
        finderMenu.addItem(.separator())
        let status = NSMenuItem(title: truncate("Permissions: \(vault.finderPermissionsStatus)", limit: 80), action: nil, keyEquivalent: "")
        status.isEnabled = false
        finderMenu.addItem(status)
        if !canAct {
            let hint = NSMenuItem(title: "Unlock and mount the vault to use these", action: nil, keyEquivalent: "")
            hint.isEnabled = false
            finderMenu.addItem(hint)
        }
        return finderMenu
    }

    /// Per-vault submenu when there are several vaults.
    static func transferLines(_ c: VaultTransferCounters) -> [String] {
        let rate = c.liveUploadBytesPerSecond()
        return [
            c.inFlight > 0
                ? "Uploading: \(c.inFlight)\(c.currentName.map { " — \($0)" } ?? "")"
                : "Uploads: idle",
            "Uploaded: \(c.completedPuts) files (\(TransferSnapshot.formatBytes(c.bytesUploaded)))",
            rate > 0 ? "Bandwidth: \(TransferSnapshot.formatRate(rate))" : nil,
            c.bytesDownloaded > 0 ? "Downloaded: \(TransferSnapshot.formatBytes(c.bytesDownloaded))" : nil,
            c.failedPuts > 0 ? "Failed: \(c.failedPuts)" : nil,
        ].compactMap { $0 }
    }

    private func vaultSubmenu(for vault: VaultController) -> NSMenu {
        let sub = NSMenu(title: vault.name)
        sub.autoenablesItems = false
        if vault.isUnlocked {
            if vault.isMounted {
                sub.addItem(actionItem("Show in Finder", #selector(showInFinder(_:)), vault: vault))
            } else {
                sub.addItem(actionItem("Mount in Finder", #selector(mountVault(_:)), vault: vault, enabled: !vault.busy))
            }
            sub.addItem(actionItem("Lock", #selector(lockVault(_:)), vault: vault, enabled: !vault.busy))
        } else {
            sub.addItem(actionItem("Unlock", #selector(unlockVault(_:)), vault: vault, enabled: !vault.busy))
        }
        sub.addItem(.separator())
        let finder = NSMenuItem(title: "Finder", action: nil, keyEquivalent: "")
        finder.submenu = finderSubmenu(for: vault, title: "Finder")
        sub.addItem(finder)
        sub.addItem(actionItem("Back Up Vault Key…", #selector(backUpVaultKey(_:)), vault: vault, enabled: !vault.busy))
        let loc = NSMenuItem(title: truncate(vault.profile.locationSummary, limit: 60), action: nil, keyEquivalent: "")
        loc.isEnabled = false
        sub.addItem(loc)
        // This vault's own transfers (the totals stay in the main menu).
        sub.addItem(.separator())
        for line in Self.transferLines(model.transfer.counters(forVault: vault.id)) {
            let item = NSMenuItem(title: truncate(line, limit: 72), action: nil, keyEquivalent: "")
            item.isEnabled = false
            sub.addItem(item)
        }
        return sub
    }

    private func vault(from sender: Any?) -> VaultController? {
        let id = (sender as? NSMenuItem)?.representedObject as? String
        return model.vault(id: id) ?? soleVault
    }

    private func truncate(_ text: String, limit: Int) -> String {
        if text.count <= limit { return text }
        return String(text.prefix(limit - 1)) + "…"
    }

    @objc private func unlockVault(_ sender: Any?) {
        guard let vault = vault(from: sender) else { return }
        Task { @MainActor in
            let ok = await vault.unlockFromMenu()
            if !ok {
                showWindowHandler()
            }
            rebuildMenu()
        }
    }

    @objc private func lockVault(_ sender: Any?) {
        vault(from: sender)?.lockFromUser()
        rebuildMenu()
    }

    @objc private func lockAll(_ sender: Any?) {
        model.lockAll()
        rebuildMenu()
    }

    @objc private func unlockAll(_ sender: Any?) {
        Task { @MainActor in
            if !(await model.unlockAllFromMenu()) {
                showWindowHandler()
            }
            rebuildMenu()
        }
    }

    @objc private func showInFinder(_ sender: Any?) {
        guard let vault = vault(from: sender) else { return }
        Task { @MainActor in await vault.showInFinder() }
    }

    @objc private func backUpVaultKey(_ sender: Any?) {
        guard let vault = vault(from: sender) else { return }
        NSApp.activate(ignoringOtherApps: true)
        Task { @MainActor in await vault.backUpVaultKeyAndReport() }
    }

    @objc private func mountVault(_ sender: Any?) {
        guard let vault = vault(from: sender) else { return }
        Task { @MainActor in await vault.mount() }
    }

    @objc private func showWindow(_ sender: Any?) {
        showWindowHandler()
    }

    @objc private func showAbout(_ sender: Any?) {
        var options: [NSApplication.AboutPanelOptionKey: Any] = [
            .applicationName: "CryptoMako",
            .applicationVersion: AppVersion.marketing,
        ]
        if let build = AppVersion.build {
            options[.version] = build
        }
        if let icon = BrandIcon.image {
            options[.applicationIcon] = icon
        }
        options[.credits] = NSAttributedString(
            string: "Version \(AppVersion.displayString)\nAGPLv3"
        )
        showWindowHandler()
        NSApp.orderFrontStandardAboutPanel(options: options)
    }

    @objc private func freeUpSpaceAll(_ sender: Any?) {
        vault(from: sender)?.freeUpSpace(folder: nil)
        showWindowHandler()
    }

    @objc private func freeUpSpaceFolder(_ sender: Any?) {
        showWindowHandler()
        guard let vault = vault(from: sender) else { return }
        Task { @MainActor in await vault.chooseFolderAndFreeUpSpace() }
    }

    @objc private func refreshFinderPermissions(_ sender: Any?) {
        showWindowHandler()
        guard let vault = vault(from: sender) else { return }
        Task { @MainActor in await vault.requestFinderCapabilityRefresh() }
    }

    @objc private func checkUpdates(_ sender: Any?) {
        Task { @MainActor in
            await UpdateChecker.checkAndPresent()
        }
    }

    @objc private func cancelBackupSync(_ sender: Any?) {
        model.cancelBackupSync()
        rebuildMenu()
    }

    @objc private func quitApp(_ sender: Any?) {
        NSApp.terminate(nil)
    }
}
