import AppKit
import CryptoMakoShared
import CryptoMakoVault
import SwiftUI

/// Window shell. Deliberately does **not** observe `VaultAppModel`: on macOS 26 every
/// re-evaluation of a TabView's `tabItem`s (bridged to toolbar items) retained another
/// copy of the tab Labels, tag projections and Observation tracking state. With the
/// model publishing ~1×/s during Sync this grew to ~160k copies (~1.4 GB) and made each
/// layout pass progressively slower (main thread pinned at 100%). Tabs now rebuild only
/// when the selected tab or window visibility changes; tab contents observe the model.
struct ContentView: View {
    let model: VaultAppModel
    @ObservedObject private var tabs: MainTabSelection
    /// Close hides the window (orderOut) instead of destroying it. While it is hidden,
    /// minimized, or fully covered, the whole tree is swapped for an empty placeholder
    /// so Sync progress / transfer polling drive no SwiftUI work at all.
    @ObservedObject private var visibility = MainWindowVisibility.shared

    init(model: VaultAppModel) {
        self.model = model
        _tabs = ObservedObject(wrappedValue: model.tabSelection)
    }

    var body: some View {
        Group {
            if visibility.isVisible {
                VStack(spacing: 0) {
                    TabView(selection: $tabs.selection) {
                        VaultTabView()
                            .tabItem { Label("Vaults", systemImage: "lock.rectangle.stack") }
                            .tag(VaultAppModel.MainTab.vault)
                        BackupView(syncEngine: model.backupSync)
                            .tabItem { Label("Backup", systemImage: "externaldrive.badge.timemachine") }
                            .tag(VaultAppModel.MainTab.backup)
                        SettingsView()
                            .tabItem { Label("Settings", systemImage: "gearshape") }
                            .tag(VaultAppModel.MainTab.settings)
                    }
                    AppVersionFooter()
                }
            } else {
                Color.clear
            }
        }
        .frame(minWidth: 620, minHeight: 560)
        .background(MainWindowAccessor())
        .modifier(AppTextSizeModifier(model: model))
        .environmentObject(model)
        .onAppear {
            // AppDelegate already called load() at launch. Only reconcile Finder lamp here.
            Task { await model.refreshMountState() }
        }
    }
}

/// Subtle version line under the tab view, visible on every tab.
/// Static string resolved once from Bundle.main; observes nothing, so it adds no
/// SwiftUI invalidation to the shell (see #68).
private struct AppVersionFooter: View {
    private static let text = "CryptoMako \(AppVersion.displayString)"

    var body: some View {
        Text(Self.text)
            .appFont(.caption2)
            .foregroundStyle(.tertiary)
            .textSelection(.enabled)
            .frame(maxWidth: .infinity, alignment: .center)
            .padding(.vertical, 4)
            .accessibilityLabel("CryptoMako version \(AppVersion.displayString)")
    }
}

/// Applies the window text size; observes the model itself so the shell above does not.
private struct AppTextSizeModifier: ViewModifier {
    @ObservedObject var model: VaultAppModel

    func body(content: Content) -> some View {
        content
            .environment(\.textPointAdjustment, model.textSize.pointAdjustment)
            .font(.system(size: CGFloat(13 + model.textSize.pointAdjustment)))
    }
}

// MARK: - Vaults tab

/// First tab: one card per vault (name, location, status pill, Unlock / Mount /
/// Lock / Show in Finder, rename, details) plus Add Vault and Lock All.
struct VaultTabView: View {
    @EnvironmentObject private var model: VaultAppModel
    @State private var showAddVault = false
    @State private var showImportVault = false
    @State private var showTransferFailures = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            header
            transferStrip
            FreeUpSpaceStatusView(reclaimer: model.spaceReclaimer)
            if !model.detail.isEmpty {
                Text(model.detail)
                    .appFont(.caption)
                    .foregroundStyle(.secondary)
                    .textSelection(.enabled)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if model.vaults.isEmpty {
                emptyState
            } else {
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 12) {
                        ForEach(model.vaults) { vault in
                            VaultCardView(vault: vault)
                        }
                    }
                    .padding(.bottom, 8)
                }
                .frame(minHeight: 0, maxHeight: .infinity)
            }
        }
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .sheet(isPresented: $showAddVault) {
            VaultEditorSheet(mode: .add)
                .environmentObject(model)
        }
        .sheet(isPresented: $showImportVault) {
            ImportVaultSheet()
                .environmentObject(model)
        }
    }

    private var header: some View {
        HStack(alignment: .center, spacing: 14) {
            BrandIcon.swiftUIImage
                .resizable()
                .interpolation(.high)
                .frame(width: 44, height: 44)
                .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                .shadow(color: .black.opacity(0.18), radius: 3, y: 1)
            VStack(alignment: .leading, spacing: 2) {
                Text("Vaults").appFont(.title)
                Text(summaryLine)
                    .appFont(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            if model.anyUnlocked && model.vaults.count > 1 {
                Button("Lock All") { model.lockAll() }
                    .help("Lock every vault and disconnect them in Finder.")
            }
            Button {
                showImportVault = true
            } label: {
                Label("Import Vault…", systemImage: "square.and.arrow.down")
            }
            .help("Add a vault from an encrypted .cryptomako-vault file or a pasted share string.")
            Button {
                showAddVault = true
            } label: {
                Label("Add Vault", systemImage: "plus")
            }
            .help("Add another Cryptomator vault on an S3-compatible bucket.")
        }
    }

    private var summaryLine: String {
        let n = model.vaults.count
        let unlocked = model.vaults.filter(\.isUnlocked).count
        let mounted = model.vaults.filter(\.isMounted).count
        if n == 0 { return "Cryptomator format-8 vaults, decrypted on this Mac." }
        return "\(n) vault\(n == 1 ? "" : "s") · \(unlocked) unlocked · \(mounted) in Finder"
    }

    private var emptyState: some View {
        VStack(spacing: 12) {
            Image(systemName: "lock.rectangle.stack")
                .font(.system(size: 40))
                .foregroundStyle(.secondary)
            Text("No vaults yet").appFont(.title3, weight: .semibold)
            Text("Add a Cryptomator vault on an S3-compatible bucket. It appears in Finder under Locations once unlocked.")
                .appFont(.callout)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
            HStack {
                Button("Add Vault…") { showAddVault = true }
                    .keyboardShortcut(.defaultAction)
                Button("Import Vault…") { showImportVault = true }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var transferStrip: some View {
        let x = model.transfer
        return HStack(spacing: 14) {
            Label(
                x.inFlight > 0 ? "Uploading \(x.inFlight)" : "Remote idle",
                systemImage: x.inFlight > 0 ? "arrow.up.circle.fill" : "checkmark.circle"
            )
            .foregroundStyle(x.inFlight > 0 ? Color.orange : Color.secondary)
            Text("\(x.completedPuts) files · \(TransferSnapshot.formatBytes(x.bytesUploaded))")
                .foregroundStyle(.secondary)
            let liveRate = x.liveUploadBytesPerSecond()
            if liveRate > 0 {
                Text(TransferSnapshot.formatRate(liveRate))
                    .foregroundStyle(.secondary)
            }
            if let name = x.currentName, x.inFlight > 0 {
                Text(name)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .foregroundStyle(.secondary)
            }
            Spacer(minLength: 0)
            if x.failedPuts > 0 {
                let currentFailures = x.currentRunUnresolvedFailures.count
                let unresolvedFailures = x.unresolvedFailures.count
                Button {
                    showTransferFailures = true
                } label: {
                    Text(
                        currentFailures > 0
                            ? "\(currentFailures) need retry"
                            : (unresolvedFailures > 0
                                ? "\(unresolvedFailures) unresolved"
                                : "\(x.failedPuts) historical failures")
                    )
                    .foregroundStyle(.red)
                }
                .buttonStyle(.plain)
                .help("Show failed transfer details")
            }
        }
        .appFont(.caption)
        .help(x.tooltip)
        .sheet(isPresented: $showTransferFailures) {
            TransferFailureSheet()
                .environmentObject(model)
        }
    }
}

/// One vault card. Observes only its own vault.
/// This vault's own uploads (Finder + Backup), not the app-wide totals.
struct VaultTransferLine: View {
    let counters: VaultTransferCounters

    var body: some View {
        HStack(spacing: 10) {
            Label(
                counters.inFlight > 0 ? "Uploading \(counters.inFlight)" : "Idle",
                systemImage: counters.inFlight > 0 ? "arrow.up.circle.fill" : "checkmark.circle"
            )
            .foregroundStyle(counters.inFlight > 0 ? Color.orange : Color.secondary)
            Text("\(counters.completedPuts) files · \(TransferSnapshot.formatBytes(counters.bytesUploaded))")
                .foregroundStyle(.secondary)
            let rate = counters.liveUploadBytesPerSecond()
            if rate > 0 {
                Text(TransferSnapshot.formatRate(rate)).foregroundStyle(.secondary)
            }
            if let name = counters.currentName, counters.inFlight > 0 {
                Text(name).lineLimit(1).truncationMode(.middle).foregroundStyle(.secondary)
            }
            if counters.failedPuts > 0 {
                Text("\(counters.failedPuts) failed")
                    .foregroundStyle(.red)
                    .help(counters.lastError ?? "Upload failures in this vault")
            }
        }
        .appFont(.caption)
        .accessibilityElement(children: .combine)
    }
}

struct VaultCardView: View {
    @EnvironmentObject private var model: VaultAppModel
    @ObservedObject var vault: VaultController
    /// Unlock prompt state; kept across app switches (see UnlockPromptDraft).
    @State private var unlockPrompt = UnlockPromptDraft()
    @State private var editAfterUnlockPrompt = false
    @State private var showRename = false
    @State private var showEdit = false
    @State private var showDetails = false
    @State private var confirmRemove = false
    @State private var alertMessage: String?
    @State private var recreateOffer: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Image(systemName: vault.isMounted ? "externaldrive.fill.badge.checkmark" : (vault.isUnlocked ? "lock.open.fill" : "lock.fill"))
                    .foregroundStyle(vault.pill.color)
                Text(vault.name)
                    .appFont(.title3, weight: .semibold)
                    .lineLimit(1)
                Button {
                    showRename = true
                } label: {
                    Image(systemName: "pencil")
                }
                .buttonStyle(.borderless)
                .help("Rename (the name shown in Finder)")
                .popover(isPresented: $showRename, arrowEdge: .bottom) {
                    RenameVaultPopover(vault: vault, isPresented: $showRename) { result in
                        handleRename(result)
                    }
                    .environmentObject(model)
                }
                StatusPill(pill: vault.pill)
                Spacer()
                actionButtons
                moreMenu
            }
            Text(vault.profile.locationSummary)
                .appFont(.caption)
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .truncationMode(.middle)
                .textSelection(.enabled)
            VaultTransferLine(counters: model.transfer.counters(forVault: vault.id))
            if !vault.connectivityBanner.isEmpty {
                Label(vault.connectivityBanner, systemImage: "wifi.slash")
                    .appFont(.caption)
                    .foregroundStyle(.red)
            }
            if !vault.detail.isEmpty {
                Text(vault.detail)
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .lineLimit(3)
                    .textSelection(.enabled)
            }
            DisclosureGroup(isExpanded: $showDetails) {
                VaultDetailsView(vault: vault)
                    .padding(.top, 6)
            } label: {
                Text("Details").appFont(.caption, weight: .medium)
            }
        }
        .padding(14)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .strokeBorder(Color.secondary.opacity(0.15))
        )
        .sheet(isPresented: $showEdit) {
            VaultEditorSheet(mode: .edit(vault))
                .environmentObject(model)
        }
        .alert("Remove \(vault.name)?", isPresented: $confirmRemove) {
            Button("Remove", role: .destructive) {
                Task {
                    if let problem = await model.removeVault(vault) { alertMessage = problem }
                }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("This locks the vault, removes it from Finder (downloaded copies on this Mac go away) and forgets its saved password and keys. Nothing is deleted from the bucket; you can add it again later.")
        }
        .alert("CryptoMako", isPresented: Binding(get: { alertMessage != nil }, set: { if !$0 { alertMessage = nil } })) {
            Button("OK", role: .cancel) {}
        } message: {
            Text(alertMessage ?? "")
        }
        .alert("Finder kept the old name", isPresented: Binding(get: { recreateOffer != nil }, set: { if !$0 { recreateOffer = nil } })) {
            Button("Re-create Finder location") {
                Task {
                    if let problem = await vault.recreateFinderLocation() { alertMessage = problem }
                }
            }
            Button("Later", role: .cancel) {}
        } message: {
            Text("The vault is renamed in CryptoMako, but Finder refused to rename its location (\(recreateOffer ?? "")). Re-creating the location applies the new name. Files you downloaded will download again when you open them. It only runs when no uploads are in flight.")
        }
        // A sheet, not a popover: a popover closes as soon as the app loses focus, which
        // lost the typed password while the user copied the secret key from another app.
        .sheet(isPresented: $unlockPrompt.isPresented, onDismiss: {
            if editAfterUnlockPrompt {
                editAfterUnlockPrompt = false
                showEdit = true
            }
        }) {
            VStack(alignment: .leading, spacing: 10) {
                Text("Unlock \(vault.name)").appFont(.headline)
                if unlockPrompt.needs.needsPassword {
                    SecureField("Vault password", text: $unlockPrompt.password)
                        .frame(width: 300)
                        .onSubmit { submitPassword() }
                }
                if unlockPrompt.needs.needsSecretKey {
                    Text(UnlockPrerequisites.secretKeyMissingNote)
                        .appFont(.caption)
                        .foregroundStyle(.secondary)
                        .frame(width: 300, alignment: .leading)
                        .fixedSize(horizontal: false, vertical: true)
                    SecureField(VaultFieldLabels.secretAccessKey, text: $unlockPrompt.secretKey)
                        .frame(width: 300)
                        .onSubmit { submitPassword() }
                }
                HStack {
                    Button("Edit connection…") {
                        unlockPrompt.cancel()
                        editAfterUnlockPrompt = true
                    }
                    Spacer()
                    Button("Cancel") { unlockPrompt.cancel() }
                        .keyboardShortcut(.cancelAction)
                    Button("Unlock") { submitPassword() }
                        .keyboardShortcut(.defaultAction)
                        .disabled(!unlockPrompt.canSubmit)
                }
            }
            .padding(20)
        }
    }

    private func submitPassword() {
        guard let typed = unlockPrompt.submit() else { return }
        if let password = typed.password { vault.password = password }
        if let secretKey = typed.secretKey { vault.secretKey = secretKey }
        Task {
            if await vault.unlockFromMenu() {
                unlockPrompt.attemptFinished(reopenWith: nil)
            } else {
                let needs = vault.unlockPrerequisites
                // Re-opens with the typed values kept when the prompt can still help.
                unlockPrompt.attemptFinished(reopenWith: needs)
                if needs.needsConnectionEdit { showEdit = true }
            }
        }
    }

    /// Open the Unlock sheet asking for exactly what is missing (typed values are kept).
    private func presentUnlockPrompt(_ needs: UnlockPrerequisites) {
        unlockPrompt.present(needs, vaultID: vault.id)
    }

    /// After a failed Unlock: ask for what is still missing instead of doing nothing.
    private func handleUnlockShortfall() {
        let needs = vault.unlockPrerequisites
        if needs.needsConnectionEdit {
            showEdit = true
        } else if needs.canPromptInline {
            presentUnlockPrompt(needs)
        }
    }

    private func handleRename(_ result: VaultController.RenameResult) {
        switch result {
        case .renamed, .refused:
            break
        case .finderKeptOldName(let why):
            recreateOffer = why
        }
    }

    @ViewBuilder
    private var actionButtons: some View {
        if vault.isUnlocked {
            if vault.isMounted {
                Button("Show in Finder") { Task { await vault.showInFinder() } }
            } else if vault.bundledApp {
                Button("Mount") { Task { await vault.mount() } }
                    .disabled(vault.busy || vault.isUnmounting)
            }
            Button("Lock") { vault.lockFromUser() }
                .disabled(vault.busy)
                .help(vault.removeFromMacWhenLocked ? VaultController.lockRemoveNote : VaultController.lockFinderNote)
        } else {
            Button("Unlock") {
                Task {
                    let needs = vault.unlockPrerequisites
                    if needs.isReady {
                        if !(await vault.unlockFromMenu()) {
                            handleUnlockShortfall()
                        }
                    } else if needs.needsConnectionEdit {
                        showEdit = true
                    } else {
                        presentUnlockPrompt(needs)
                    }
                }
            }
            .disabled(vault.busy)
        }
    }

    private var moreMenu: some View {
        Menu {
            Button("Edit Connection…") { showEdit = true }
            Button("Rename…") { showRename = true }
            Divider()
            Button("Refresh Finder") { Task { await vault.refreshFinderMount() } }
                .disabled(vault.busy || vault.isUnmounting || !vault.isUnlocked)
            Button(vault.isUnmounting ? "Unmounting…" : "Unmount from Finder") { Task { await vault.unmount() } }
                .disabled(vault.isUnmounting || !vault.isMounted)
            Divider()
            Button("Free Up Space (Whole Vault)") { vault.freeUpSpace(folder: nil) }
                .disabled(!vault.isUnlocked || !vault.isMounted)
            Button("Free Up Space in Folder…") { Task { await vault.chooseFolderAndFreeUpSpace() } }
                .disabled(!vault.isUnlocked || !vault.isMounted)
            Button("Refresh Finder Permissions (Remove Download)") { Task { await vault.requestFinderCapabilityRefresh() } }
                .disabled(!vault.isUnlocked || !vault.isMounted)
            Divider()
            Button("Back Up Vault Key…") { Task { await vault.backUpVaultKeyAndReport() } }
                .disabled(vault.busy)
                .help(VaultKeyBackup.explanation)
            Button("Export Vault…") { Task { await vault.exportVault() } }
                .help("Save this vault's connection and saved passwords to an encrypted .cryptomako-vault file, to import it on another Mac.")
            Button("Share Vault…") { Task { await ShareWindowController.show(vault: vault) } }
                .help("Show this vault's connection and saved passwords, with a share string and QR code, after Touch ID or your login password.")
            Divider()
            Button("Remove Vault…", role: .destructive) {
                if let reason = model.removeBlockedReason(vault) {
                    alertMessage = reason
                } else {
                    confirmRemove = true
                }
            }
        } label: {
            Image(systemName: "ellipsis.circle")
        }
        .menuStyle(.borderlessButton)
        .fixedSize()
        .help("More actions for \(vault.name)")
    }
}

struct StatusPill: View {
    let pill: VaultController.Pill

    var body: some View {
        Text(pill.label)
            .appFont(.caption2, weight: .semibold)
            .padding(.horizontal, 8)
            .padding(.vertical, 2)
            .background(pill.color.opacity(0.16))
            .foregroundStyle(pill.color)
            .clipShape(Capsule())
            .accessibilityLabel("Status: \(pill.label)")
    }
}

/// Rename popover with live validation of the Finder name rules.
struct RenameVaultPopover: View {
    @EnvironmentObject private var model: VaultAppModel
    @ObservedObject var vault: VaultController
    @Binding var isPresented: Bool
    var onResult: (VaultController.RenameResult) -> Void
    @State private var text = ""
    @State private var error: String?
    @State private var working = false

    private var problem: String? {
        VaultFinderName.problem(text, others: model.otherVaultNames(except: vault.id))?.description
    }

    private var renameFinderNote: String {
        if let custom = vault.finderName {
            return "Finder keeps showing “\(VaultFinderName.sidebarName(forDisplayName: custom))” (set in Edit Connection)."
        }
        let shown = VaultFinderName.defaultFinderName(forVaultName: text)
        return VaultFieldLabels.finderSidebarNote(shown) + " (~/Library/CloudStorage/\(VaultFinderName.cloudStorageFolderName(shown)))."
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(VaultFieldLabels.vaultName).appFont(.headline)
            TextField(VaultFieldLabels.vaultName, text: $text)
                .frame(width: 260)
                .onSubmit { apply() }
            Text(error ?? problem ?? renameFinderNote)
                .appFont(.caption2)
                .foregroundStyle(error != nil || problem != nil ? Color.red : Color.secondary)
                .frame(width: 260, alignment: .leading)
                .fixedSize(horizontal: false, vertical: true)
            HStack {
                Spacer()
                Button("Cancel") { isPresented = false }
                Button("Rename") { apply() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(problem != nil || working)
            }
        }
        .padding(14)
        .onAppear { text = vault.name }
    }

    private func apply() {
        guard problem == nil else { return }
        working = true
        Task {
            let result = await vault.rename(to: text)
            working = false
            switch result {
            case .refused(let why):
                error = why
            case .renamed, .finderKeptOldName:
                isPresented = false
                onResult(result)
            }
        }
    }
}

/// Session info, listing, delete-root and auto-reconnect for one vault.
struct VaultDetailsView: View {
    @ObservedObject var vault: VaultController
    @State private var deleteRootName = ""
    @State private var confirmDeleteRoot = false
    @State private var deleteRootConfirmTyped = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            pipelineStatus
            if vault.isUnlocked {
                HStack(alignment: .top, spacing: 10) {
                    Image(systemName: "person.crop.circle.fill")
                        .foregroundStyle(.teal)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(vault.sessionUser).appFont(.callout, weight: .medium)
                        Text(vault.sessionLocation)
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                    }
                }
            }
            Toggle(
                "Automatic connect / reconnect",
                isOn: Binding(
                    get: { vault.settings.autoReconnect },
                    set: { vault.settings.autoReconnect = $0; vault.onAutoReconnectChanged() }
                )
            )
            .toggleStyle(.checkbox)
            .help("Unlock on launch and reconnect when the S3 endpoint becomes reachable again (VPN/internet).")
            Toggle(
                LeaveNoTraces.settingTitle,
                isOn: Binding(
                    get: { vault.removeFromMacWhenLocked },
                    set: { vault.removeFromMacWhenLocked = $0; vault.onRemoveFromMacChanged() }
                )
            )
            .toggleStyle(.checkbox)
            .help(LeaveNoTraces.settingHelp)
            if vault.removeFromMacWhenLocked {
                Text(LeaveNoTraces.limitsNote)
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Toggle(
                SpotlightHiding.settingTitle,
                isOn: Binding(
                    get: { vault.hideFromSpotlight },
                    set: { vault.hideFromSpotlight = $0; vault.onHideFromSpotlightChanged() }
                )
            )
            .toggleStyle(.checkbox)
            .help(SpotlightHiding.settingHelp)
            if vault.hideFromSpotlight {
                Text(SpotlightHiding.limitsNote)
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            HStack {
                Button("List root") { Task { await vault.refreshListing(listMode: .root) } }
                    .disabled(vault.busy || !vault.isUnlocked)
                Button("List recursive") { Task { await vault.refreshListing(listMode: .recursive) } }
                    .disabled(vault.busy || !vault.isUnlocked)
                Spacer()
                if !vault.listingLines.isEmpty {
                    Text("\(vault.listingEntryCount) entries")
                        .appFont(.caption2)
                        .foregroundStyle(.secondary)
                }
            }
            ScrollView {
                Text(vault.listingText)
                    .appFont(.caption, design: .monospaced)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
                    .padding(4)
            }
            .frame(height: 140)
            .background(Color(nsColor: .textBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 6))
            HStack {
                TextField("Root item to delete", text: $deleteRootName)
                    .textFieldStyle(.roundedBorder)
                Button("Delete from vault…", role: .destructive) {
                    deleteRootConfirmTyped = ""
                    confirmDeleteRoot = true
                }
                .disabled(vault.busy || !vault.isUnlocked || deleteRootName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                .alert("Permanently delete from \(vault.name)?", isPresented: $confirmDeleteRoot) {
                    TextField("Type \(deleteRootName) to confirm", text: $deleteRootConfirmTyped)
                    Button("Delete permanently", role: .destructive) {
                        let target = deleteRootName.trimmingCharacters(in: .whitespacesAndNewlines)
                        guard deleteRootConfirmTyped == target, !target.isEmpty else { return }
                        Task { await vault.deleteRootItem(named: target) }
                        deleteRootConfirmTyped = ""
                    }
                    .disabled(
                        deleteRootConfirmTyped != deleteRootName.trimmingCharacters(in: .whitespacesAndNewlines)
                            || deleteRootName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                    )
                    Button("Cancel", role: .cancel) { deleteRootConfirmTyped = "" }
                } message: {
                    Text("This cannot be undone. Type the exact root name \"\(deleteRootName)\" to enable Delete.")
                }
            }
            .help("For huge folders — Finder Trash hits Error -36 while remote deletes run.")
            Text("Finder permissions: \(vault.finderPermissionsStatus)")
                .appFont(.caption2)
                .foregroundStyle(.secondary)
                .lineLimit(2)
            HStack {
                Button("Share Vault…") { Task { await ShareWindowController.show(vault: vault) } }
                    .help("Show this vault's connection and saved passwords, with a share string and QR code, after Touch ID or your login password.")
                Button("Export Vault…") { Task { await vault.exportVault() } }
                    .help("Save this vault's connection and saved passwords to an encrypted .cryptomako-vault file.")
                Spacer()
            }
        }
    }

    private var pipelineStatus: some View {
        HStack(spacing: 16) {
            lamp(
                symbol: vault.settings.isLocal ? "folder.fill" : "externaldrive.connected.to.line.below",
                title: vault.settings.isLocal ? "Local" : "S3",
                subtitle: vault.endpointReachable == false ? "No connectivity" : (vault.storageLamp == .on ? "Connected" : "Not connected"),
                lamp: vault.storageLamp
            )
            lamp(
                symbol: "lock.open.fill",
                title: "Vault",
                subtitle: vault.vaultLamp == .on ? "Unlocked" : (vault.vaultLamp == .pending ? "Unlocking…" : "Locked"),
                lamp: vault.vaultLamp
            )
            lamp(
                symbol: "macwindow",
                title: "Finder",
                subtitle: vault.finderLamp == .on ? "Mounted" : "Not mounted",
                lamp: vault.finderLamp
            )
            Spacer(minLength: 0)
        }
    }

    private func lamp(symbol: String, title: String, subtitle: String, lamp: VaultController.StageLamp) -> some View {
        HStack(spacing: 6) {
            Image(systemName: symbol)
                .foregroundStyle(lamp.color)
            VStack(alignment: .leading, spacing: 0) {
                Text(title).appFont(.caption, weight: .semibold)
                Text(subtitle).appFont(.caption2).foregroundStyle(.secondary)
            }
        }
        .help("\(title): \(subtitle)")
    }
}

/// Add Vault / Edit Connection sheet.
struct VaultEditorSheet: View {
    enum Mode {
        case add
        case edit(VaultController)
    }

    @EnvironmentObject private var model: VaultAppModel
    @Environment(\.dismiss) private var dismiss
    let mode: Mode

    @State private var settings = VaultSettings()
    @State private var secretKey = ""
    @State private var password = ""
    @State private var name = ""
    @State private var nameEdited = false
    /// "Name in Finder" (empty = the vault name; Finder shows "CryptoMako - <name>").
    @State private var finderName = ""
    @State private var unlockNow = true
    @State private var error: String?
    @State private var working = false
    @State private var loaded = false
    // New-vault creation (Add mode, S3): what is at the bucket/prefix.
    @State private var probe: VaultCreation.ProbeState = .unknown
    @State private var probeGeneration = 0
    @State private var confirmPassword = ""
    @State private var acknowledgedNoRecovery = false

    private var editing: VaultController? {
        if case .edit(let v) = mode { return v }
        return nil
    }

    private var nameProblem: String? {
        VaultFinderName.problem(name, others: model.otherVaultNames(except: editing?.id))?.description
    }

    private var finderNameProblem: String? {
        let shown = VaultFinderName.storedFinderName(finderName)
            ?? VaultFinderName.defaultFinderName(forVaultName: editing?.name ?? name)
        return VaultFinderName.finderNameProblem(shown, others: model.otherFinderNames(except: editing?.id))?.description
    }

    private func fieldHelp(_ text: String) -> some View {
        Text(text)
            .appFont(.caption2)
            .foregroundStyle(.secondary)
            .fixedSize(horizontal: false, vertical: true)
    }

    private var connectionProblem: String? {
        if settings.isLocal { return settings.localVaultPath.isEmpty ? "Choose the vault directory." : nil }
        if let p = settings.s3EndpointProblem { return p }
        if settings.bucket.isEmpty { return VaultFieldLabels.missingBucket }
        if settings.accessKey.isEmpty { return VaultFieldLabels.missingAccessKeyID }
        if editing == nil && secretKey.isEmpty { return VaultFieldLabels.missingSecretAccessKey }
        return nil
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(editing == nil ? "Add Vault" : "Edit \(editing?.name ?? "Vault")")
                .appFont(.title2, weight: .semibold)
            Form {
                Section("Connection") {
                    Picker("Storage", selection: $settings.storageMode) {
                        Text("S3").tag(VaultSettings.StorageMode.s3)
                        Text("Local").tag(VaultSettings.StorageMode.local)
                    }
                    .pickerStyle(.segmented)
                    if settings.storageMode == .local {
                        HStack {
                            TextField(VaultFieldLabels.localFolder, text: $settings.localVaultPath)
                            Button("Choose…") { chooseLocal() }
                        }
                        Text("Local vaults are for testing; Finder only mounts S3 vaults.")
                            .appFont(.caption2)
                            .foregroundStyle(.secondary)
                    } else {
                        TextField(VaultFieldLabels.endpoint, text: $settings.endpoint, prompt: Text(VaultFieldLabels.endpointPrompt))
                        fieldHelp(VaultFieldLabels.endpointHelp)
                        TextField(VaultFieldLabels.region, text: $settings.region, prompt: Text(VaultFieldLabels.regionPrompt))
                        fieldHelp(VaultFieldLabels.regionHelp)
                        TextField(VaultFieldLabels.bucket, text: $settings.bucket, prompt: Text(VaultFieldLabels.bucketPrompt))
                        TextField(VaultFieldLabels.prefix, text: $settings.prefix, prompt: Text(VaultFieldLabels.prefixPrompt))
                        Text("Vault file: \(settings.vaultObjectKeyPreview)")
                            .appFont(.caption2)
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        TextField(VaultFieldLabels.accessKeyID, text: $settings.accessKey, prompt: Text(VaultFieldLabels.accessKeyIDPrompt))
                        SecureField(
                            VaultFieldLabels.secretAccessKey,
                            text: $secretKey,
                            prompt: Text(editing == nil ? VaultFieldLabels.secretAccessKeyPrompt : VaultFieldLabels.secretAccessKeyKeepPrompt)
                        )
                    }
                    if !creatingNew {
                        SecureField(
                            VaultFieldLabels.vaultPassword,
                            text: $password,
                            prompt: editing == nil ? nil : Text(VaultFieldLabels.vaultPasswordKeepPrompt)
                        )
                    }
                }
                if editing == nil && settings.storageMode == .s3 {
                    bucketCheckSection
                }
                if editing == nil {
                    Section("Name") {
                        TextField(VaultFieldLabels.vaultName, text: Binding(
                            get: { name },
                            set: { name = $0; nameEdited = true }
                        ))
                        Text(nameProblem ?? VaultFieldLabels.vaultNameHelp)
                            .appFont(.caption2)
                            .foregroundStyle(nameProblem == nil ? Color.secondary : Color.red)
                        TextField(
                            VaultFieldLabels.finderName,
                            text: $finderName,
                            prompt: Text(VaultFinderName.defaultFinderName(forVaultName: name))
                        )
                        Text(finderNameProblem ?? VaultFieldLabels.finderNameHelp(vaultName: name))
                            .appFont(.caption2)
                            .foregroundStyle(finderNameProblem == nil ? Color.secondary : Color.red)
                        Toggle("Unlock and mount in Finder now", isOn: $unlockNow)
                        Toggle("Automatic connect / reconnect", isOn: $settings.autoReconnect)
                    }
                } else {
                    Section("Finder") {
                        TextField(
                            VaultFieldLabels.finderName,
                            text: $finderName,
                            prompt: Text(VaultFinderName.defaultFinderName(forVaultName: editing?.name ?? ""))
                        )
                        Text(finderNameProblem ?? VaultFieldLabels.finderNameHelp(vaultName: editing?.name ?? ""))
                            .appFont(.caption2)
                            .foregroundStyle(finderNameProblem == nil ? Color.secondary : Color.red)
                    }
                }
            }
            .formStyle(.grouped)
            if let error {
                Text(error).appFont(.caption).foregroundStyle(.red)
            }
            HStack {
                Spacer()
                Button("Cancel") {
                    clearDraft()
                    dismiss()
                }
                    .keyboardShortcut(.cancelAction)
                if creatingNew {
                    Button(working ? "Creating…" : "Create New Vault") { submitCreate() }
                        .keyboardShortcut(.defaultAction)
                        .disabled(working || connectionProblem != nil || nameProblem != nil || finderNameProblem != nil || createProblem != nil)
                        .help(connectionProblem ?? nameProblem ?? createProblem ?? "")
                } else {
                    Button(editing == nil ? "Add Vault" : "Save") { submit() }
                        .keyboardShortcut(.defaultAction)
                        .disabled(working || connectionProblem != nil || finderNameProblem != nil || (editing == nil && (nameProblem != nil || password.isEmpty || addBlockedByProbe)))
                        .help(connectionProblem ?? nameProblem ?? (addBlockedByProbe ? "There is no vault at this location yet." : ""))
                }
            }
        }
        .padding(20)
        .frame(minWidth: 520, minHeight: 560)
        .onAppear {
            guard !loaded else { return }
            loaded = true
            // Restore an unfinished draft (non-secret fields from defaults, secrets
            // from memory) so switching apps or a rebuilt sheet never loses input.
            let secrets = VaultEditorSecrets.shared.get(vaultID: draftID)
            secretKey = secrets.secretKey
            password = secrets.password
            confirmPassword = secrets.confirmPassword
            acknowledgedNoRecovery = secrets.acknowledgedNoRecovery
            if let draft = Self.draftStore.load(vaultID: draftID) {
                name = draft.name
                nameEdited = draft.nameEdited
                unlockNow = draft.unlockNow
                settings = draft.settings
            } else if let v = editing {
                settings = v.settings
            }
            if let v = editing { finderName = v.finderName ?? "" } else {
                settings = VaultSettings()
                name = ""
            }
        }
        .onChange(of: settings) { _, _ in saveDraft() }
        .onChange(of: name) { _, _ in saveDraft() }
        .onChange(of: unlockNow) { _, _ in saveDraft() }
        .onChange(of: secretKey) { _, _ in saveSecrets() }
        .onChange(of: password) { _, _ in saveSecrets() }
        .onChange(of: confirmPassword) { _, _ in saveSecrets() }
        .onChange(of: acknowledgedNoRecovery) { _, _ in saveSecrets() }
        .onChange(of: settings.bucket) { _, _ in suggestName(); scheduleProbe() }
        .onChange(of: settings.endpoint) { _, _ in scheduleProbe() }
        .onChange(of: settings.region) { _, _ in scheduleProbe() }
        .onChange(of: settings.accessKey) { _, _ in scheduleProbe() }
        .onChange(of: secretKey) { _, _ in scheduleProbe() }
        .onChange(of: settings.storageMode) { _, _ in scheduleProbe() }
        .onChange(of: settings.prefix) { _, _ in suggestName(); scheduleProbe() }
        .onChange(of: settings.localVaultPath) { _, _ in suggestName() }
    }

    // MARK: Draft (autosave)

    private static let draftStore = VaultEditorDraftStore()

    /// nil = Add Vault; the vault id for Edit Connection.
    private var draftID: String? { editing?.id }

    private func saveDraft() {
        guard loaded else { return }
        if let v = editing, settings == v.settings {
            Self.draftStore.clear(vaultID: draftID) // nothing changed: no draft to keep
            return
        }
        let draft = VaultEditorDraft(settings: settings, name: name, nameEdited: nameEdited, unlockNow: unlockNow)
        if editing == nil, draft == VaultEditorDraft(settings: VaultSettings()) {
            Self.draftStore.clear(vaultID: draftID) // untouched sheet
            return
        }
        Self.draftStore.save(draft, vaultID: draftID)
    }

    /// Secrets stay in process memory only (never defaults or disk).
    private func saveSecrets() {
        guard loaded else { return }
        var v = VaultEditorSecrets.Values()
        v.secretKey = secretKey
        v.password = password
        v.confirmPassword = confirmPassword
        v.acknowledgedNoRecovery = acknowledgedNoRecovery
        VaultEditorSecrets.shared.set(v, vaultID: draftID)
    }

    /// On Cancel or success.
    private func clearDraft() {
        Self.draftStore.clear(vaultID: draftID)
        VaultEditorSecrets.shared.clear(vaultID: draftID)
    }

    /// Add mode, S3, and the bucket/prefix has no vault: offer to create one.
    private var creatingNew: Bool {
        editing == nil && settings.storageMode == .s3 && probe == .empty
    }

    /// Add Vault only makes sense where a vault exists (or we could not check).
    private var addBlockedByProbe: Bool {
        guard editing == nil, settings.storageMode == .s3 else { return false }
        switch probe {
        case .empty, .partial, .checking: return true
        default: return false
        }
    }

    private var createProblem: String? {
        if let p = VaultCreator.passwordProblem(password, confirm: confirmPassword) { return p }
        if !acknowledgedNoRecovery { return "Confirm that you understand the password can't be recovered." }
        return nil
    }

    @ViewBuilder
    private var bucketCheckSection: some View {
        Section("Vault at this location") {
            HStack {
                switch probe {
                case .unknown:
                    Label("Fill in the connection to check the bucket.", systemImage: "questionmark.circle")
                        .foregroundStyle(.secondary)
                case .checking:
                    ProgressView().controlSize(.small)
                    Text("Checking for vault.cryptomator…").foregroundStyle(.secondary)
                case .existingVault:
                    Label("Found an existing vault. Enter its password to add it.", systemImage: "checkmark.seal.fill")
                        .foregroundStyle(.green)
                case .empty:
                    Label("No vault here yet. You can create a new one.", systemImage: "plus.circle.fill")
                        .foregroundStyle(.blue)
                case .partial(let keys):
                    Label("Some vault files exist (\(keys.joined(separator: ", "))) but no complete vault. Nothing will be created or changed here.", systemImage: "exclamationmark.triangle.fill")
                        .foregroundStyle(.orange)
                case .failed(let why):
                    Label("Couldn't check: \(why)", systemImage: "wifi.exclamationmark")
                        .foregroundStyle(.red)
                        .lineLimit(3)
                }
                Spacer()
                Button("Check Again") { runProbe() }
                    .disabled(connectionProblem != nil || probe == .checking)
            }
            .appFont(.caption)
            if creatingNew {
                SecureField("New vault password", text: $password)
                SecureField("Confirm password", text: $confirmPassword)
                let strength = PasswordStrength.evaluate(password)
                if !password.isEmpty {
                    HStack(spacing: 6) {
                        ProgressView(value: Double(strength.rawValue), total: 3)
                            .frame(width: 90)
                            .tint(strength >= .strong ? .green : (strength >= .fair ? .orange : .red))
                        Text(strength.label).appFont(.caption2).foregroundStyle(.secondary)
                    }
                }
                if !confirmPassword.isEmpty && confirmPassword != password {
                    Text("The passwords don't match.").appFont(.caption2).foregroundStyle(.red)
                }
                Label {
                    Text("This password can't be recovered or reset, by CryptoMako or anyone. If you lose it, or the vault's masterkey file, the files are gone. Store the password in your password manager, and after creating the vault use Back Up Vault Key… in its ••• menu to save a copy of the key files.")
                } icon: {
                    Image(systemName: "exclamationmark.octagon.fill").foregroundStyle(.red)
                }
                .appFont(.caption)
                Toggle("I understand the password can't be recovered", isOn: $acknowledgedNoRecovery)
            }
        }
    }

    private func scheduleProbe() {
        guard editing == nil else { return }
        probeGeneration += 1
        let generation = probeGeneration
        probe = .unknown
        guard settings.storageMode == .s3, connectionProblem == nil else { return }
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 700_000_000)
            guard generation == probeGeneration else { return }
            runProbe()
        }
    }

    private func runProbe() {
        guard editing == nil, settings.storageMode == .s3, connectionProblem == nil else { return }
        probeGeneration += 1
        let generation = probeGeneration
        probe = .checking
        var snapshot = settings
        snapshot.normalizeForSave()
        let secret = secretKey
        Task { @MainActor in
            let result = await VaultCreation.probe(settings: snapshot, secretKey: secret)
            guard generation == probeGeneration else { return }
            probe = result
        }
    }

    private func submitCreate() {
        error = nil
        guard createProblem == nil, nameProblem == nil, finderNameProblem == nil, connectionProblem == nil else { return }
        working = true
        var snapshot = settings
        snapshot.normalizeForSave()
        let secret = secretKey
        let pass = password
        let vaultName = name
        let finderNameValue = finderName
        let mount = unlockNow
        Task { @MainActor in
            defer { working = false }
            do {
                _ = try await VaultCreation.create(settings: snapshot, secretKey: secret, password: pass)
            } catch {
                self.error = error.localizedDescription
                runProbe()
                return
            }
            do {
                let vault = try model.addVault(name: vaultName, finderName: finderNameValue, settings: snapshot, secretKey: secret, password: pass)
                vault.detail = "Created a new vault. Use Back Up Vault Key… in the ••• menu to keep a copy of its key files."
                if mount {
                    Task { await vault.unlock(listMode: .root) }
                }
                clearDraft()
                dismiss()
            } catch {
                self.error = "The vault was created on the bucket, but adding it here failed: \(error.localizedDescription). Use Add Vault with the same connection to open it."
            }
        }
    }

    private func suggestName() {
        guard editing == nil, !nameEdited else { return }
        name = VaultFinderName.suggested(for: settings, others: model.vaults.map(\.name))
    }

    private func chooseLocal() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.message = "Select a Cryptomator vault directory (contains vault.cryptomator)."
        if panel.runModal() == .OK, let url = panel.url {
            settings.localVaultPath = url.path
        }
    }

    private func submit() {
        error = nil
        if let v = editing {
            if v.isUnlocked && v.settings != settings {
                error = "Lock the vault before changing its connection."
                return
            }
            v.settings = settings
            if !secretKey.isEmpty { v.secretKey = secretKey }
            if !password.isEmpty { v.password = password }
            v.save(persistSecrets: true)
            v.startConnectivityMonitor()
            if VaultFinderName.storedFinderName(finderName) != v.finderName {
                let wanted = finderName
                working = true
                Task { @MainActor in
                    defer { working = false }
                    switch await v.setFinderName(wanted) {
                    case .refused(let why):
                        error = "Connection saved. Name in Finder not changed: \(why)"
                    case .renamed, .finderKeptOldName:
                        clearDraft()
                        dismiss()
                    }
                }
                return
            }
            clearDraft()
            dismiss()
            return
        }
        working = true
        do {
            let vault = try model.addVault(name: name, finderName: finderName, settings: settings, secretKey: secretKey, password: password)
            if unlockNow {
                Task { await vault.unlock(listMode: .root) }
            }
            clearDraft()
            dismiss()
        } catch {
            self.error = error.localizedDescription
        }
        working = false
    }
}

private struct TransferFailureSheet: View {
    @Environment(\.dismiss) private var dismiss
    @EnvironmentObject private var model: VaultAppModel

    private var failures: [TransferFailure] {
        model.transfer.failureHistory.sorted { $0.timestamp > $1.timestamp }
    }

    private var retryableSourceCount: Int {
        Set(
            model.transfer.currentRunUnresolvedFailures
                .filter(\.retryable)
                .compactMap(\.sourceID)
        ).count
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("Transfer failures")
                        .appFont(.title2, weight: .semibold)
                    if let started = model.transfer.latestRunStartedAt {
                        Text("Latest run started \(started.formatted(date: .abbreviated, time: .standard))")
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
                Spacer()
                Button("Done") { dismiss() }
                    .keyboardShortcut(.cancelAction)
            }

            if failures.isEmpty {
                if model.transfer.failedPuts > 0 {
                    ContentUnavailableView(
                        "Legacy failure count",
                        systemImage: "exclamationmark.triangle",
                        description: Text(
                            "\(model.transfer.failedPuts) failures predate detailed history. Clear history to remove the old count."
                        )
                    )
                } else {
                    ContentUnavailableView(
                        "No transfer failures",
                        systemImage: "checkmark.circle",
                        description: Text("Detailed failures from future Backup runs will appear here.")
                    )
                }
            } else {
                HStack(spacing: 14) {
                    Text("\(model.transfer.currentRunUnresolvedFailures.count) unresolved in latest run")
                    Text("\(model.transfer.unresolvedFailures.count) unresolved in history")
                }
                .appFont(.caption)
                .foregroundStyle(.secondary)

                List(failures) { failure in
                    VStack(alignment: .leading, spacing: 5) {
                        HStack {
                            Text(failure.path)
                                .appFont(.body, design: .monospaced)
                                .lineLimit(2)
                                .truncationMode(.middle)
                                .textSelection(.enabled)
                            Spacer()
                            Text(failure.status == .resolved ? "Resolved" : (failure.retryable ? "Retryable" : "Needs attention"))
                                .appFont(.caption, weight: .semibold)
                                .foregroundStyle(
                                    failure.status == .resolved
                                        ? Color.green
                                        : (failure.retryable ? Color.orange : Color.red)
                                )
                        }
                        Text(
                            "\(failure.timestamp.formatted(date: .abbreviated, time: .standard)) · \(failure.category) · \(failure.operation) · \(failure.attempts) attempt\(failure.attempts == 1 ? "" : "s")"
                        )
                        .appFont(.caption)
                        .foregroundStyle(.secondary)
                        Text(failure.message)
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                            .lineLimit(3)
                            .textSelection(.enabled)
                    }
                    .padding(.vertical, 4)
                }
                .frame(minHeight: 260)
            }

            HStack {
                Button("Retry failed") {
                    model.retryFailedTransfers()
                    dismiss()
                }
                .disabled(retryableSourceCount == 0 || model.backupSync.isRunning)
                .help("Rerun affected Backup sources; unchanged files are skipped")
                Spacer()
                Button("Clear history", role: .destructive) {
                    model.clearTransferFailureHistory()
                }
                .disabled(model.transfer.failedPuts == 0 && failures.isEmpty)
            }
        }
        .padding(20)
        .frame(minWidth: 700, minHeight: 420)
    }
}

// MARK: - Backup tab

private struct TransferModePicker: View {
    @Binding var mode: AppPreferences.BackupTransferMode
    let disabled: Bool

    var body: some View {
        Picker("Transfer mode", selection: $mode) {
            Text("Backup").tag(AppPreferences.BackupTransferMode.backup)
            Text("Sync").tag(AppPreferences.BackupTransferMode.sync)
        }
        .pickerStyle(.segmented)
        .labelsHidden()
        .disabled(disabled)
        .help("Backup = put/update only. Sync = put/update plus delete vault-only files under this source’s Backups folder.")
    }
}

struct BackupView: View {
    @EnvironmentObject private var model: VaultAppModel
    @ObservedObject var syncEngine: BackupSyncEngine
    @State private var showAddSMB = false
    @State private var smbURLText = "smb://"
    @State private var smbUsername = ""
    @State private var smbPassword = ""
    @State private var smbBusy = false
    @State private var smbFormError = ""
    @State private var smbPhaseLabel = ""
    @State private var smbAddTask: Task<Void, Never>?
    @State private var smbAddToken = UUID()
    @State private var prefs = AppPreferences.load()
    @State private var prefsReady = false
    @State private var confirmRunAll = false

    private var transferMode: AppPreferences.BackupTransferMode {
        prefs.backupTransferMode
    }

    private var runVerb: String {
        transferMode == .sync ? "Sync" : "Backup"
    }

    private var runAllLabel: String {
        transferMode == .sync ? "Sync all" : "Backup all"
    }

    /// Why Backup all / the per-folder buttons cannot start; shown next to them.
    private var startBlockedReason: String? {
        // Gate on any destination vault being unlocked (per-source destinations).
        _ = syncEngine.isRunning
        return model.backupStartBlockedReason
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Backup")
                .appFont(.title2, weight: .semibold)
            Text("Pick local folders or add an explicit SMB share (smb://…). Transfer uses bounded parallel remote puts (many small/medium, few large) so it does not fill CloudStorage like rclone-into-Finder did. SMB mounts under /Volumes are remounted on demand and auto-cap workers so the share is not thrashed; fail-closed if the share drops. Never deletes files on the source.")
                .appFont(.callout)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            GroupBox("Transfer mode") {
                VStack(alignment: .leading, spacing: 8) {
                    // Own view: re-evaluating a segmented Picker inside BackupView on every
                    // Sync progress publish retained its tag projections (see ContentView).
                    TransferModePicker(mode: $prefs.backupTransferMode, disabled: syncEngine.isRunning)

                    if transferMode == .backup {
                        Text("Backup copies and updates into the vault. It never deletes the local source, and it does not remove vault files that are missing locally.")
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    } else {
                        Text("Sync copies and updates, then deletes ciphertext in the vault under each source’s Backups/<folder>/ that is missing from the local tree. It never deletes the local source. Prefer Backup unless you intentionally want vault orphans removed.")
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
                .padding(4)
            }

            GroupBox("Sync volume (macFUSE — optional)") {
                Text("Not required for Backup / Sync. Use the direct put path when FUSE is blocked by policy; data still lands in vault Backups/ and shows in the Finder CryptoMako mount after refresh.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)

                VStack(alignment: .leading, spacing: 8) {
                    Text(model.fuseMount.statusSummary)
                        .appFont(.caption)
                        .textSelection(.enabled)
                    HStack {
                        if model.vaults.count > 1 {
                            SyncVolumeVaultMenu(
                                vaults: model.vaults.map { VaultChoice(id: $0.id, name: $0.name, unlocked: $0.isUnlocked) },
                                selectedID: model.syncVolumeVault?.id,
                                disabled: syncEngine.isRunning,
                                onSelect: { model.setSyncVolumeVault($0) }
                            )
                        }
                        Button(model.fuseMount.isMounted ? "Mounted" : "Mount sync volume") {
                            model.mountSyncVolume()
                        }
                        .disabled(model.syncVolumeVault?.isUnlocked != true || model.fuseMount.isMounted)
                        Button("Unmount") { model.unmountSyncVolume() }
                            .disabled(!model.fuseMount.isMounted)
                    }
                }
                .padding(4)
            }

            syncStatus

            GroupBox("Source folders") {
                VStack(alignment: .leading, spacing: 8) {
                    if model.backupSources.isEmpty {
                        Text("No folders yet.")
                            .foregroundStyle(.secondary)
                            .appFont(.callout)
                    } else {
                        ScrollView {
                        ForEach(model.backupSources) { source in
                            HStack(alignment: .center, spacing: 10) {
                                VStack(alignment: .leading, spacing: 2) {
                                    HStack(spacing: 6) {
                                        Text(source.vaultFolderName)
                                            .appFont(.body, weight: .medium)
                                        if source.isSMB {
                                            Text("SMB")
                                                .appFont(.caption2, weight: .semibold)
                                                .padding(.horizontal, 6)
                                                .padding(.vertical, 1)
                                                .background(Color.accentColor.opacity(0.15))
                                                .foregroundStyle(Color.accentColor)
                                                .clipShape(Capsule())
                                        }
                                    }
                                    Text(source.displayLocation)
                                        .appFont(.caption)
                                        .foregroundStyle(.secondary)
                                        .lineLimit(2)
                                        .textSelection(.enabled)
                                    if source.isSMB, source.path != source.displayLocation {
                                        Text(source.path)
                                            .appFont(.caption2)
                                            .foregroundStyle(.tertiary)
                                            .lineLimit(1)
                                            .textSelection(.enabled)
                                    }
                                    let destination = model.destinationState(for: source)
                                    HStack(spacing: 6) {
                                        BackupDestinationChip(state: destination, folder: source.vaultFolderName)
                                            .equatable()
                                        if model.vaults.count > 1 || destination == .removed {
                                            BackupDestinationMenu(
                                                vaults: model.vaults.map { VaultChoice(id: $0.id, name: $0.name, unlocked: $0.isUnlocked) },
                                                selectedID: model.destinationVault(for: source)?.id,
                                                folder: source.vaultFolderName,
                                                disabled: syncEngine.isRunning,
                                                onSelect: { model.setDestination($0, for: source.id) }
                                            )
                                            .equatable()
                                        }
                                    }
                                    // Previous successful completion stays visible while this
                                    // source (or another) is mid-run; live phase is on the right.
                                    TimelineView(.periodic(from: .now, by: 60)) { context in
                                        Text(
                                            LastSyncFormatting.sourceLine(
                                                lastFullSyncAt: source.lastFullSyncAt,
                                                now: context.date
                                            )
                                        )
                                        .appFont(.caption2)
                                        .foregroundStyle(.secondary)
                                        .lineLimit(1)
                                        .accessibilityLabel(
                                            LastSyncFormatting.sourceLine(
                                                lastFullSyncAt: source.lastFullSyncAt,
                                                now: context.date
                                            )
                                        )
                                    }
                                }
                                Spacer(minLength: 8)
                                if syncEngine.isRunning, syncEngine.currentSourceName == source.vaultFolderName {
                                    HStack(spacing: 6) {
                                        // Static glyph: a per-row indeterminate spinner kept the
                                        // whole Backup tree in a continuous redraw/layout pass.
                                        Image(systemName: "arrow.triangle.2.circlepath")
                                            .imageScale(.small)
                                            .foregroundStyle(.secondary)
                                            .accessibilityLabel("Syncing")
                                        Text(syncEngine.phaseLabel.isEmpty ? "Syncing…" : syncEngine.phaseLabel)
                                            .appFont(.caption)
                                            .foregroundStyle(.secondary)
                                            .lineLimit(1)
                                    }
                                    .frame(minWidth: 88, alignment: .trailing)
                                }
                                Button(runVerb) {
                                    model.startBackupSync(sourceID: source.id)
                                }
                                .disabled(syncEngine.isRunning || model.hasPendingBackupGroups)
                                .help(model.destinationState(for: source).blockedReason ?? startBlockedReason ?? (transferMode == .sync
                                      ? "Sync this folder into \(model.destinationVault(for: source)?.name ?? "the vault") › Backups/\(source.vaultFolderName)/ (puts + delete vault-only files under that folder)"
                                      : "Backup this folder into \(model.destinationVault(for: source)?.name ?? "the vault") › Backups/\(source.vaultFolderName)/ (put/update only; no vault deletes)"))
                                Button(role: .destructive) {
                                    model.removeBackupSource(source.id)
                                } label: {
                                    Image(systemName: "minus.circle.fill")
                                }
                                .buttonStyle(.borderless)
                                .disabled(syncEngine.isRunning)
                            }
                            Divider()
                        }
                        }
                        // Grow with the window so several sources stay visible without scrolling.
                        // Add/Cancel/Backup-all stay outside this ScrollView (intrinsic height).
                        // ScrollView already takes the proposed height; an extra unbounded
                        // flexible frame here only added another nested sizing pass.
                        .frame(minHeight: 280)
                    }
                    HStack {
                        Button("Add folders…") { model.addBackupFolder() }
                            .disabled(syncEngine.isRunning)
                        Button("Add SMB share…") {
                            smbFormError = ""
                            smbURLText = "smb://"
                            smbUsername = ""
                            smbPassword = ""
                            showAddSMB = true
                        }
                        .disabled(syncEngine.isRunning)
                        .help("Mount smb://server/share via macOS and add it as a Backup source")
                        Spacer()
                        if syncEngine.isRunning {
                            Button("Cancel", role: .destructive) { model.cancelBackupSync() }
                                .help("Stop the in-progress transfer (vault data already uploaded is kept; source is never deleted)")
                        }
                        Button(runAllLabel) { confirmRunAll = true }
                            .disabled(startBlockedReason != nil)
                            .confirmationDialog("\(runAllLabel)?", isPresented: $confirmRunAll, titleVisibility: .visible) {
                                Button(runAllLabel) { model.startBackupSync() }
                                Button("Cancel", role: .cancel) {}
                            } message: {
                                Text(model.backupPlanSummary().joined(separator: "\n"))
                            }
                            .help(startBlockedReason ?? (transferMode == .sync
                                  ? "Sync every listed folder: put/update then delete vault-only files under each Backups/<folder>/"
                                  : "Backup every listed folder: put/update only (no vault deletes, no source deletes)"))
                        Button("Sync via rclone+FUSE") { model.startRcloneBackupSync() }
                            .disabled(model.syncVolumeVault?.isUnlocked != true || model.backupSources.isEmpty || syncEngine.isRunning || model.hasPendingBackupGroups || !RcloneDriver.isAvailable)
                            .help("rclone copy into /Volumes/CryptoMakoSync; FUSE flushes each file to MinIO")
                    }
                    BackupStartFeedback(
                        blockedReason: startBlockedReason,
                        startError: model.backupStartError,
                        onDismiss: { model.clearBackupStartError() }
                    )
                }
                .padding(4)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
            }
            .frame(minHeight: 340, maxHeight: .infinity)
            .layoutPriority(1)
            .sheet(isPresented: $showAddSMB) {
                addSMBSheet
            }

            if !model.rcloneLog.isEmpty {
                GroupBox("rclone output") {
                    ScrollView {
                        Text(model.rcloneLog)
                            .appFont(.caption2, design: .monospaced)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .textSelection(.enabled)
                    }
                    .frame(maxHeight: 120)
                }
            }

            GroupBox("Related settings") {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Bandwidth cap, put-worker concurrency, and path excludes live in Settings.")
                        .appFont(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 10) {
                        Button("Transfer mode…") { model.openSettings(section: .transferMode) }
                        Button("Bandwidth…") { model.openSettings(section: .bandwidth) }
                        Button("Sync workers…") { model.openSettings(section: .syncWorkers) }
                        Button("Excludes…") { model.openSettings(section: .excludes) }
                    }
                }
                .padding(4)
                .frame(maxWidth: .infinity, alignment: .leading)
            }

            Text("Finder File Provider stays the viewer. Bulk transfer uses direct puts or rclone→\(FuseMountController.preferredMountURL.path). Source folders are never deleted.")
                .appFont(.caption2)
                .foregroundStyle(.secondary)
                .lineLimit(2)

            Spacer(minLength: 0)
        }
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .onAppear {
            prefs = AppPreferences.load()
            prefsReady = true
        }
        .onChange(of: prefs.backupTransferMode) { _, mode in
            guard prefsReady else { return }
            do {
                // Merge into disk prefs so a stale Backup-tab copy cannot wipe
                // bandwidth / worker knobs saved from Settings mid-Sync.
                var latest = AppPreferences.load()
                latest.backupTransferMode = mode
                try latest.save()
            } catch {
                model.detail = "Could not save transfer mode: \(error.localizedDescription)"
            }
        }
        .onExitCommand(perform: syncEngine.isRunning ? { model.cancelBackupSync() } : nil)
    }

    @ViewBuilder
    private var addSMBSheet: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Add SMB share")
                .appFont(.title3, weight: .semibold)
            Text("CryptoMako uses macOS mounting under /Volumes (NetFS / system Connect to Server — no embedded SMB client). Password is stored in Keychain; remount-on-demand before Sync. macOS may prompt to connect or for Local Network access. After mount you can use the share root or pick a subfolder.")
                .appFont(.callout)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            TextField("smb://server/share/optional/path", text: $smbURLText)
                .textFieldStyle(.roundedBorder)
            TextField("Username (optional)", text: $smbUsername)
                .textFieldStyle(.roundedBorder)
            SecureField("Password", text: $smbPassword)
                .textFieldStyle(.roundedBorder)
            if !smbFormError.isEmpty {
                Text(smbFormError)
                    .appFont(.caption)
                    .foregroundStyle(.red)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if smbBusy {
                HStack(spacing: 8) {
                    ProgressView()
                        .controlSize(.small)
                    Text(smbPhaseLabel.isEmpty ? SMBAddPhase.checkingServer.label : smbPhaseLabel)
                        .appFont(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            HStack {
                Button("Cancel") {
                    if smbBusy {
                        cancelSMBAdd()
                    } else {
                        smbPassword = ""
                        showAddSMB = false
                    }
                }
                .keyboardShortcut(.cancelAction)
                .help(smbBusy ? "Stop waiting for this share. Nothing is added." : "Close without adding")
                Spacer()
                Button(smbBusy ? "Mounting…" : "Mount & add") {
                    startSMBAdd()
                }
                .keyboardShortcut(.defaultAction)
                .disabled(smbBusy || smbURLText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(20)
        .frame(minWidth: 420)
        .onDisappear {
            if smbBusy { cancelSMBAdd() }
        }
    }

    /// Mount + add off the main thread; the sheet stays responsive and Cancel stops at once.
    private func startSMBAdd() {
        let token = UUID()
        smbAddToken = token
        smbBusy = true
        smbFormError = ""
        smbPhaseLabel = SMBAddPhase.checkingServer.label
        let url = smbURLText
        let user = smbUsername
        let pass = smbPassword
        smbAddTask = Task { @MainActor in
            do {
                let added = try await model.addSMBShare(
                    urlString: url,
                    username: user,
                    password: pass,
                    promptForSubfolder: true,
                    onPhase: { phase in
                        if smbAddToken == token, smbBusy { smbPhaseLabel = phase.label }
                    }
                )
                guard smbAddToken == token, !Task.isCancelled else { return }
                finishSMBAdd()
                smbPassword = ""
                if added || model.detail.contains("already in the list") {
                    showAddSMB = false
                } else {
                    smbFormError = model.detail
                }
            } catch {
                guard smbAddToken == token, !Task.isCancelled else { return }
                finishSMBAdd()
                smbFormError = error is CancellationError
                    ? "Stopped. Nothing was added."
                    : error.localizedDescription
            }
        }
    }

    private func finishSMBAdd() {
        smbBusy = false
        smbPhaseLabel = ""
        smbAddTask = nil
    }

    private func cancelSMBAdd() {
        smbAddTask?.cancel()
        smbAddToken = UUID()
        finishSMBAdd()
        smbFormError = "Stopped. Nothing was added. If a macOS Connect to Server window is still open, close it there."
    }

    @ViewBuilder
    private func backupProgressLabels(_ engine: BackupSyncEngine) -> some View {
        HStack {
            VStack(alignment: .leading, spacing: 1) {
                Text("\(engine.phaseLabel.isEmpty ? "Syncing…" : engine.phaseLabel) · \(engine.progressPercentLabel)")
                    .appFont(.body, weight: .semibold)
                if let into = model.lastBackupVaultName {
                    Text("\(engine.currentSourceName.isEmpty ? "Backup" : engine.currentSourceName) → \(into)")
                        .appFont(.caption, weight: .medium)
                        .foregroundStyle(Color.accentColor)
                }
            }
            Spacer()
            if engine.walkFinished {
                Text("\(engine.filesUploaded)/\(max(engine.filesToUpload, engine.filesUploaded)) files · \(TransferSnapshot.formatBytes(engine.bytesUploaded))/\(TransferSnapshot.formatBytes(max(engine.bytesToUpload, engine.bytesUploaded)))")
                    .foregroundStyle(.secondary)
            } else {
                Text("Discovered \(engine.filesDiscovered.formatted()) · \(TransferSnapshot.formatBytes(engine.bytesDiscovered))")
                    .foregroundStyle(.secondary)
            }
        }
    }

    @ViewBuilder
    private var syncStatus: some View {
        let engine = syncEngine
        GroupBox(model.lastBackupVaultName.map { "Last transfer → \($0)" } ?? "Last transfer") {
            VStack(alignment: .leading, spacing: 6) {
                switch engine.state {
                case .idle:
                    Text("Idle")
                        .foregroundStyle(.secondary)
                case .running:
                    Group {
                        if engine.hasDeterminateUploadProgress {
                            ProgressView(value: engine.progressFraction) {
                                backupProgressLabels(engine)
                            }
                        } else {
                            // Scan phase: static empty bar (no indeterminate animation).
                            ProgressView(value: 0.0) {
                                backupProgressLabels(engine)
                            }
                        }
                    }
                    // Provisional mid-scan tally, or settled remaining after the walk.
                    if !engine.remainingLabel.isEmpty {
                        Text(engine.remainingLabel)
                            .appFont(.body, weight: .medium)
                            .foregroundStyle(engine.walkFinished ? .primary : .secondary)
                    }
                    HStack(spacing: 8) {
                        Text(engine.counterBreakdown)
                        if engine.filesDeleted > 0 || engine.phase == .pruning {
                            Text("· Vault deleted \(engine.filesDeleted)")
                        }
                    }
                    .appFont(.caption)
                    .foregroundStyle(.secondary)
                    .lineLimit(2)
                    .minimumScaleFactor(0.85)
                    if !engine.walkFinished {
                        Text(BackupUploadProgress.scanningCaption)
                            .appFont(.caption2)
                            .foregroundStyle(.tertiary)
                    }
                    if engine.uploadBytesPerSecond > 0 {
                        Text("Job bandwidth: \(TransferSnapshot.formatRate(engine.uploadBytesPerSecond))")
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                    }
                    if !engine.putWorkersLabel.isEmpty {
                        Text(engine.putWorkersLabel)
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                    }
                    if !engine.currentSourceName.isEmpty {
                        Text("Folder: \(engine.currentSourceName)")
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                    }
                    if !engine.currentPath.isEmpty {
                        Text(engine.currentPath)
                            .appFont(.caption)
                            .lineLimit(2)
                            .truncationMode(.middle)
                            .foregroundStyle(.secondary)
                    }
                    Button("Cancel", role: .destructive) { model.cancelBackupSync() }
                        .help("Stop the in-progress transfer (vault uploads kept; source never deleted). Escape also cancels.")
                case .finished(let files, let bytes):
                    if engine.filesDeleted > 0 {
                        Text("Finished — \(files) files, \(TransferSnapshot.formatBytes(bytes)) processed; removed \(engine.filesDeleted) vault-only item(s). Source untouched.")
                            .foregroundStyle(.green)
                    } else {
                        Text("Finished — \(files) files, \(TransferSnapshot.formatBytes(bytes)) processed (skipped + uploaded). Source untouched.")
                            .foregroundStyle(.green)
                    }
                case .failed(let message):
                    Text(message)
                        .foregroundStyle(.red)
                        .textSelection(.enabled)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(4)
        }
    }
}



// MARK: - Backup start feedback

/// Shown under the Backup buttons so a click never looks like it did nothing:
/// the reason the buttons are disabled, or why the last start was refused.
private struct BackupStartFeedback: View {
    let blockedReason: String?
    let startError: String
    let onDismiss: () -> Void

    var body: some View {
        if !startError.isEmpty {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Image(systemName: "exclamationmark.triangle.fill")
                    .foregroundStyle(.red)
                Text(startError)
                    .appFont(.caption)
                    .foregroundStyle(.red)
                    .textSelection(.enabled)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 8)
                Button("Dismiss", action: onDismiss)
                    .appFont(.caption)
            }
            .accessibilityElement(children: .combine)
        } else if let blockedReason {
            Text(blockedReason)
                .appFont(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }
}

// MARK: - Free up space status

/// Observes only the reclaimer so eviction progress does not redraw the Vault tab.
struct FreeUpSpaceStatusView: View {
    @ObservedObject var reclaimer: SpaceReclaimer

    var body: some View {
        if let line = reclaimer.statusLine {
            HStack(spacing: 8) {
                if reclaimer.isRunning {
                    ProgressView().controlSize(.small)
                } else {
                    Image(systemName: "externaldrive.badge.checkmark")
                        .foregroundStyle(.secondary)
                }
                Text(line)
                    .appFont(.caption)
                    .textSelection(.enabled)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 8)
                if reclaimer.isRunning {
                    Button("Cancel") { reclaimer.cancel() }
                        .appFont(.caption)
                } else {
                    Button("Dismiss") { reclaimer.clearStatus() }
                        .appFont(.caption)
                        .buttonStyle(.borderless)
                }
            }
        }
    }
}


// MARK: - Backup destination pickers

/// Destination shown next to each Backup source ("folder → vault").
enum BackupDestinationState: Equatable {
    case ready(name: String, detail: String)
    case locked(name: String, detail: String)
    case removed
    case noVaults

    /// Why this source can't run (nil = ready).
    var blockedReason: String? {
        switch self {
        case .ready: return nil
        case .locked(let name, _): return "Unlock \(name) to back up this folder."
        case .removed: return "Its destination vault was removed. Pick another vault."
        case .noVaults: return "Add a vault first."
        }
    }
}

/// Prominent "→ Vault" chip with the bucket in secondary text, plus a warning
/// state when the vault is locked, removed, or there are none.
struct BackupDestinationChip: View, Equatable {
    let state: BackupDestinationState
    let folder: String

    var body: some View {
        HStack(spacing: 6) {
            Image(systemName: "arrow.right")
                .foregroundStyle(.secondary)
            switch state {
            case .ready(let name, let detail):
                chip(name, icon: "externaldrive.fill", tint: .accentColor)
                Text("Backups/\(folder)/ · \(detail)")
                    .appFont(.caption2).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
            case .locked(let name, let detail):
                chip(name, icon: "lock.fill", tint: .orange)
                Text("Locked: unlock to back up · \(detail)")
                    .appFont(.caption2).foregroundStyle(.orange).lineLimit(1).truncationMode(.middle)
            case .removed:
                chip("Destination removed", icon: "exclamationmark.triangle.fill", tint: .red)
                Text("Pick a vault; this folder won't back up until then")
                    .appFont(.caption2).foregroundStyle(.red).lineLimit(1)
            case .noVaults:
                chip("No vault", icon: "exclamationmark.triangle.fill", tint: .red)
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityLabel(accessibilityText)
        .help(state.blockedReason ?? "Backs up into this vault")
    }

    var accessibilityText: String {
        switch state {
        case .ready(let name, _): return "Destination \(name), Backups/\(folder)"
        case .locked(let name, _): return "Destination \(name), locked"
        case .removed: return "Destination vault removed"
        case .noVaults: return "No destination vault"
        }
    }

    private func chip(_ text: String, icon: String, tint: Color) -> some View {
        Label(text, systemImage: icon)
            .appFont(.caption, weight: .semibold)
            .lineLimit(1)
            .padding(.horizontal, 8)
            .padding(.vertical, 2)
            .background(tint.opacity(0.15))
            .foregroundStyle(tint)
            .clipShape(Capsule())
    }
}

/// Plain value for pickers so rows re-render only when names / lock state change.
struct VaultChoice: Equatable, Identifiable {
    let id: String
    let name: String
    let unlocked: Bool
}

/// Per-source destination: a compact pull-down ("→ Vault › Backups/<folder>/").
/// A Menu, not a Picker: Picker tag projections leaked under Sync progress (see ContentView).
struct BackupDestinationMenu: View, Equatable {
    let vaults: [VaultChoice]
    let selectedID: String?
    let folder: String
    let disabled: Bool
    let onSelect: (String) -> Void

    static func == (a: Self, b: Self) -> Bool {
        a.vaults == b.vaults && a.selectedID == b.selectedID && a.folder == b.folder && a.disabled == b.disabled
    }

    var body: some View {
        let selected = vaults.first { $0.id == selectedID }
        Menu {
            ForEach(vaults) { v in
                Button {
                    onSelect(v.id)
                } label: {
                    if v.id == selectedID {
                        Label(v.name + (v.unlocked ? "" : " (locked)"), systemImage: "checkmark")
                    } else {
                        Text(v.name + (v.unlocked ? "" : " (locked)"))
                    }
                }
            }
        } label: {
            // The chip next to it shows the destination; this only changes it.
            Text(selected == nil ? "Choose vault…" : "Change…")
                .appFont(.caption2)
        }
        .menuStyle(.borderlessButton)
        .fixedSize()
        .disabled(disabled)
        .help("Vault this folder backs up into")
    }
}

/// Which vault the optional macFUSE sync volume (rclone) uses.
struct SyncVolumeVaultMenu: View, Equatable {
    let vaults: [VaultChoice]
    let selectedID: String?
    let disabled: Bool
    let onSelect: (String) -> Void

    static func == (a: Self, b: Self) -> Bool {
        a.vaults == b.vaults && a.selectedID == b.selectedID && a.disabled == b.disabled
    }

    var body: some View {
        Menu {
            ForEach(vaults) { v in
                Button(v.name + (v.unlocked ? "" : " (locked)")) { onSelect(v.id) }
            }
        } label: {
            Text("Vault: \(vaults.first { $0.id == selectedID }?.name ?? "Choose…")")
        }
        .fixedSize()
        .disabled(disabled)
        .help("The sync volume and rclone write into this vault")
    }
}
