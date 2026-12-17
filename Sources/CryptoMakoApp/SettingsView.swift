import AppKit
import CryptoMakoShared
import SwiftUI

/// App Settings: About/updates, network proxy, Sync bandwidth, put-worker tuning, and Backup Sync excludes.
/// Changes auto-persist (no explicit Save). Proxy applies after Unlock/reconnect; Sync knobs on next Sync run.
struct SettingsView: View {
    @EnvironmentObject private var model: VaultAppModel

    @State private var prefs = AppPreferences.load()
    @State private var proxyPassword = ""
    @State private var excludes = BackupSyncExcludesStore.load()
    @State private var customDirectoryName = ""
    @State private var statusMessage = ""
    @State private var enabledDefaultDirs: Set<String> = []
    @State private var ready = false
    @State private var checkingUpdates = false
    @State private var exportingLogs = false

    private let defaultDirCatalog = BackupSyncExcludes.defaultDirectoryNames.sorted()
    private let defaultFileCatalog = BackupSyncExcludes.defaultFileNames.sorted()
    private let defaultExtCatalog = BackupSyncExcludes.defaultFileExtensions.sorted()

    var body: some View {
        ScrollViewReader { proxy in
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    Text("Settings")
                        .appFont(.title2, weight: .semibold)
                    Text("Text size, network, Backup/Sync mode, Sync workers & bandwidth, path excludes, logging, and About. Vault endpoint / bucket / password stay on the Vault tab. Changes save automatically.")
                        .appFont(.callout)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)

                    aboutSection
                        .id(VaultAppModel.SettingsSection.about)
                    appearanceSection
                    networkSection
                        .id(VaultAppModel.SettingsSection.network)
                    transferModeSection
                        .id(VaultAppModel.SettingsSection.transferMode)
                    bandwidthSection
                        .id(VaultAppModel.SettingsSection.bandwidth)
                    syncWorkersSection
                        .id(VaultAppModel.SettingsSection.syncWorkers)
                    excludesSection
                        .id(VaultAppModel.SettingsSection.excludes)
                    finderStorageSection
                    loggingSection

                    if !statusMessage.isEmpty {
                        Text(statusMessage)
                            .appFont(.caption)
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                    }

                    Text("Proxy changes apply after Unlock / reconnect (URLSession pools are built at unlock). Bandwidth cap applies live to a running Sync; workers and excludes apply to the next Sync run.")
                        .appFont(.caption2)
                        .foregroundStyle(.tertiary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .padding(20)
                .frame(maxWidth: .infinity, alignment: .topLeading)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .onAppear {
                reloadFromDisk()
                ready = true
                scrollToFocus(using: proxy)
            }
            .onChange(of: model.settingsFocus) { _, _ in
                scrollToFocus(using: proxy)
            }
            .onChange(of: prefs) { _, _ in
                guard ready else { return }
                persistPrefs()
            }
            .onChange(of: excludes) { _, _ in
                guard ready else { return }
                persistExcludes()
            }
            .onChange(of: enabledDefaultDirs) { _, _ in
                guard ready else { return }
                persistExcludes()
            }
            .onChange(of: proxyPassword) { _, _ in
                guard ready else { return }
                persistProxyPassword()
            }
        }
    }

    // MARK: - Appearance

    private var appearanceSection: some View {
        GroupBox("Appearance") {
            VStack(alignment: .leading, spacing: 8) {
                Picker("Text size", selection: $prefs.textSize) {
                    Text("Compact").tag(AppPreferences.TextSize.compact)
                    Text("Standard").tag(AppPreferences.TextSize.standard)
                    Text("Large").tag(AppPreferences.TextSize.large)
                    Text("Extra Large").tag(AppPreferences.TextSize.extraLarge)
                }
                .pickerStyle(.segmented)
                Text("Standard is 2 points larger than Compact. Large and Extra Large add 2 points more each. The window updates as soon as you choose.")
                    .appFont(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Logging

    /// Shared contract (docs/logging.md): prefs key logLevel, default warning, read live
    /// by the app, the File Provider extension and the Sync volume.
    private var loggingSection: some View {
        GroupBox("Logging") {
            VStack(alignment: .leading, spacing: 8) {
                Toggle("Write diagnostic logs", isOn: Binding(
                    get: { prefs.logLevel != .off },
                    set: { prefs.logLevel = $0 ? .defaultLevel : .off }
                ))
                Picker("Level", selection: Binding(
                    get: { prefs.logLevel == .off ? LogLevel.defaultLevel : prefs.logLevel },
                    set: { prefs.logLevel = $0 }
                )) {
                    ForEach(LogLevel.selectable, id: \.self) { level in
                        Text(level.title).tag(level)
                    }
                }
                .pickerStyle(.segmented)
                .disabled(prefs.logLevel == .off)
                Text("Logs go to the macOS unified log (Console, subsystem net.gschimmel.cryptomako). Warnings is the default; Debug is for troubleshooting. File names, paths, keys, tokens and passwords are never written in the clear at any level. The app, Finder integration and the Sync volume pick up a change within a few seconds.")
                    .appFont(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                HStack {
                    Button(exportingLogs ? "Exporting…" : "Export Logs…") {
                        exportingLogs = true
                        Task { @MainActor in
                            let message = await LogExporter.exportWithSavePanel()
                            if !message.isEmpty { statusMessage = message }
                            exportingLogs = false
                        }
                    }
                    .disabled(exportingLogs)
                    Button("Open Console") {
                        NSWorkspace.shared.open(URL(fileURLWithPath: "/System/Applications/Utilities/Console.app"))
                    }
                }
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - About

    private var aboutSection: some View {
        GroupBox("About") {
            VStack(alignment: .leading, spacing: 10) {
                HStack(alignment: .center, spacing: 12) {
                    BrandIcon.swiftUIImage
                        .resizable()
                        .frame(width: 48, height: 48)
                        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                    VStack(alignment: .leading, spacing: 2) {
                        Text("CryptoMako")
                            .appFont(.headline)
                        Text("Version \(AppVersion.displayString)")
                            .appFont(.callout)
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        Text("AGPLv3 · github.com/guillebot/cryptomako")
                            .appFont(.caption2)
                            .foregroundStyle(.tertiary)
                    }
                    Spacer(minLength: 0)
                }

                HStack(spacing: 10) {
                    Button {
                        Task { @MainActor in
                            checkingUpdates = true
                            await UpdateChecker.checkAndPresent()
                            checkingUpdates = false
                        }
                    } label: {
                        if checkingUpdates {
                            ProgressView()
                                .controlSize(.small)
                            Text("Checking…")
                        } else {
                            Text("Check for Updates…")
                        }
                    }
                    .disabled(checkingUpdates)

                    Button("About panel…") {
                        if let delegate = NSApp.delegate as? AppDelegate {
                            delegate.showAbout()
                        }
                    }
                }

                Text("Update checks use the public GitHub Releases API. Private repos or no published release show a clear message — never crashes.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Network / Proxy

    private var networkSection: some View {
        GroupBox("Network / Proxy") {
            // VStack (not Form): nested Form inside ScrollView/GroupBox on macOS
            // proposes unbounded widths and clips/scatters controls off-screen.
            VStack(alignment: .leading, spacing: 10) {
                Text("Proxy mode")
                    .appFont(.caption, weight: .semibold)
                Picker("Proxy mode", selection: $prefs.proxyMode) {
                    Text("System").tag(AppPreferences.ProxyMode.system)
                    Text("Direct").tag(AppPreferences.ProxyMode.direct)
                    Text("Custom").tag(AppPreferences.ProxyMode.custom)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .frame(maxWidth: .infinity)

                if prefs.proxyMode == .custom {
                    TextField("Host", text: $prefs.proxyHost)
                        .textFieldStyle(.roundedBorder)
                    TextField("Port", value: $prefs.proxyPort, format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(maxWidth: 120)
                    TextField("Username (optional)", text: $prefs.proxyUsername)
                        .textFieldStyle(.roundedBorder)
                    SecureField("Password (optional, Keychain)", text: $proxyPassword)
                        .textFieldStyle(.roundedBorder)
                }

                Text(proxyHelp)
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private var proxyHelp: String {
        switch prefs.proxyMode {
        case .system:
            return "Uses the macOS system proxy / PAC. Default."
        case .direct:
            return "Bypasses HTTP(S) system proxies for CryptoMako S3 sessions (useful behind Zscaler-style middleboxes when you want a direct path)."
        case .custom:
            return "Routes S3 URLSessions through the given HTTP(S) proxy. Password is stored in the Keychain; host/port/user in app-group JSON."
        }
    }

    // MARK: - Transfer mode

    private var transferModeSection: some View {
        GroupBox("Backup / Sync mode") {
            VStack(alignment: .leading, spacing: 10) {
                Picker("Transfer mode", selection: $prefs.backupTransferMode) {
                    Text("Backup").tag(AppPreferences.BackupTransferMode.backup)
                    Text("Sync").tag(AppPreferences.BackupTransferMode.sync)
                }
                .pickerStyle(.segmented)
                .labelsHidden()

                if prefs.backupTransferMode == .backup {
                    Text("Backup (default): copy/update source → vault. Never deletes the local source. Does not remove vault files missing from source.")
                        .appFont(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                } else {
                    Text("Sync: copy/update, then delete vault ciphertext under Backups/<folder>/ that is missing from the local source. Never deletes the local source. Prefer Backup unless you want vault orphans removed.")
                        .appFont(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Text("Prefs key backupTransferMode (\"backup\" | \"sync\"). Applies on the next run.")
                    .appFont(.caption2)
                    .foregroundStyle(.tertiary)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Bandwidth

    private var bandwidthSection: some View {
        GroupBox("Backup Sync bandwidth") {
            VStack(alignment: .leading, spacing: 10) {
                Toggle("Limit Sync upload bandwidth", isOn: $prefs.limitSyncUploadBandwidth)
                if prefs.limitSyncUploadBandwidth {
                    HStack {
                        Text("Cap")
                        TextField("Mbps", value: $prefs.syncUploadCapMbps, format: .number.precision(.fractionLength(0...1)))
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 72)
                        Text("Mbps")
                            .foregroundStyle(.secondary)
                        Stepper("", value: $prefs.syncUploadCapMbps, in: 1...1000, step: 5)
                            .labelsHidden()
                    }
                }
                Text("Applies only to Backup Sync puts (token-bucket pacing). Finder File Provider transfers are unchanged. Cap changes apply to a running Sync after each in-flight put finishes (next post-put charge); Job bandwidth uses a short sliding average so the new regime shows within a few seconds. Worker counts still need the next Sync.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Finder storage (eviction)

    private var finderStorageSection: some View {
        GroupBox("Finder storage") {
            VStack(alignment: .leading, spacing: 10) {
                Toggle("Automatically free up space", isOn: $prefs.autoEviction.enabled)
                if prefs.autoEviction.enabled {
                    HStack {
                        Text("Files not opened for")
                        TextField("days", value: $prefs.autoEviction.minDaysSinceAccess, format: .number)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 60)
                        Text("days")
                            .foregroundStyle(.secondary)
                        Stepper("", value: $prefs.autoEviction.minDaysSinceAccess, in: 0...3650, step: 1)
                            .labelsHidden()
                    }
                    HStack {
                        Text("and at least")
                        TextField("MB", value: $prefs.autoEviction.minFileSizeMB, format: .number)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 72)
                        Text("MB (0 = any size)")
                            .foregroundStyle(.secondary)
                        Stepper("", value: $prefs.autoEviction.minFileSizeMB, in: 0...100_000, step: 5)
                            .labelsHidden()
                    }
                }
                Text("Downloaded vault files take local disk space. Freeing space makes them online-only again (Finder: right-click → Remove Download). Nothing is deleted from the vault, and files that are still uploading, not on the vault yet, or in conflict are kept. When on, CryptoMako checks every \(Int(AutoEvictionPolicy.intervalHours)) hours while the vault is unlocked and mounted. Manual: Vault → Finder → Free up space.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Sync workers

    private var syncWorkersSection: some View {
        GroupBox("Backup Sync workers") {
            VStack(alignment: .leading, spacing: 10) {
                workerRow(
                    title: "Small files",
                    help: "Concurrent puts under 256 KB (many tiny files).",
                    value: $prefs.syncSmallPutConcurrency,
                    range: 1...256,
                    step: 8
                )
                workerRow(
                    title: "Medium files",
                    help: "Concurrent puts 256 KB .. 32 MB.",
                    value: $prefs.syncMediumPutConcurrency,
                    range: 1...128,
                    step: 4
                )
                workerRow(
                    title: "Large files",
                    help: "Concurrent puts over 32 MB (memory-bound).",
                    value: $prefs.syncLargePutConcurrency,
                    range: 1...16,
                    step: 1
                )
                Button("Reset to defaults (96 / 32 / 4)") {
                    prefs.syncSmallPutConcurrency = 96
                    prefs.syncMediumPutConcurrency = 32
                    prefs.syncLargePutConcurrency = 4
                }
                .appFont(.caption)
                Toggle("Cap workers for network sources (SMB / NFS / AFP mounts)", isOn: $prefs.capSMBPutWorkers)
                Text(networkWorkersCaption)
                    .appFont(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Text("Surfaces the BackupSyncEngine put pools. Higher small/medium counts fill a home uplink; keep large low to avoid multi-GB streams. Network sources (smb:// shares and folders on an SMB/NFS/AFP/WebDAV mount) cap at \(SyncPutWorkerCounts.networkSourceCap.summary) when the toggle is on, so the share is not thrashed. Applies on the next Sync run.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    /// Effective worker counts for local vs. network sources with the current values.
    private var networkWorkersCaption: String {
        let local = prefs.effectivePutWorkers(isNetworkSource: false)
        let network = prefs.effectivePutWorkers(isNetworkSource: true)
        if network.summary == local.summary {
            return "Effective workers: \(local.summary) for all sources."
        }
        return "Effective workers: local \(local.summary) · network sources \(network.summary)."
    }

    private func workerRow(
        title: String,
        help: String,
        value: Binding<Int>,
        range: ClosedRange<Int>,
        step: Int
    ) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(title)
                Spacer()
                TextField("", value: value, format: .number)
                    .frame(width: 56)
                    .multilineTextAlignment(.trailing)
                Stepper("", value: value, in: range, step: step)
                    .labelsHidden()
            }
            Text(help)
                .appFont(.caption2)
                .foregroundStyle(.tertiary)
        }
    }

    // MARK: - Excludes

    private var excludesSection: some View {
        GroupBox("Backup Sync excludes") {
            VStack(alignment: .leading, spacing: 10) {
                Text("Directory names (skip entire trees)")
                    .appFont(.caption, weight: .semibold)
                FlowChips(
                    items: defaultDirCatalog,
                    isOn: { enabledDefaultDirs.contains($0) },
                    toggle: { name in
                        if enabledDefaultDirs.contains(name) {
                            enabledDefaultDirs.remove(name)
                            excludes.directoryNames.remove(name)
                        } else {
                            enabledDefaultDirs.insert(name)
                            excludes.directoryNames.insert(name)
                        }
                    }
                )

                let customDirs = excludes.directoryNames.subtracting(BackupSyncExcludes.defaultDirectoryNames).sorted()
                if !customDirs.isEmpty {
                    Text("Custom directories")
                        .appFont(.caption, weight: .semibold)
                    ForEach(customDirs, id: \.self) { name in
                        HStack {
                            Text(name)
                            Spacer()
                            Button(role: .destructive) {
                                excludes.directoryNames.remove(name)
                            } label: {
                                Image(systemName: "minus.circle.fill")
                            }
                            .buttonStyle(.borderless)
                        }
                    }
                }

                HStack {
                    TextField("Add directory name", text: $customDirectoryName)
                        .textFieldStyle(.roundedBorder)
                    Button("Add") { addCustomDirectory() }
                        .disabled(customDirectoryName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }

                Divider()

                Text("File names")
                    .appFont(.caption, weight: .semibold)
                FlowChips(
                    items: defaultFileCatalog,
                    isOn: { excludes.fileNames.contains($0) },
                    toggle: { name in
                        if excludes.fileNames.contains(name) {
                            excludes.fileNames.remove(name)
                        } else {
                            excludes.fileNames.insert(name)
                        }
                    }
                )

                Text("Extensions (no dot)")
                    .appFont(.caption, weight: .semibold)
                FlowChips(
                    items: defaultExtCatalog,
                    isOn: { excludes.fileExtensions.contains($0) },
                    toggle: { ext in
                        if excludes.fileExtensions.contains(ext) {
                            excludes.fileExtensions.remove(ext)
                        } else {
                            excludes.fileExtensions.insert(ext)
                        }
                    }
                )

                Text("Applies to the next Sync run (scan + upload). Already-queued Sync keeps its snapshot.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(4)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Persistence

    private func scrollToFocus(using proxy: ScrollViewProxy) {
        guard let focus = model.settingsFocus else { return }
        DispatchQueue.main.async {
            withAnimation {
                proxy.scrollTo(focus, anchor: .top)
            }
            // Clear so re-opening the same section still scrolls next time.
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) {
                if model.settingsFocus == focus {
                    model.settingsFocus = nil
                }
            }
        }
    }

    private func reloadFromDisk() {
        prefs = AppPreferences.load()
        model.textSize = prefs.textSize
        excludes = BackupSyncExcludesStore.load()
        enabledDefaultDirs = Set(excludes.directoryNames).intersection(BackupSyncExcludes.defaultDirectoryNames)
        proxyPassword = (try? CredentialStore.readSharedOrLocal(
            account: AppIdentifiers.proxyPasswordAccount
        )) ?? ""
        statusMessage = ""
    }

    private func addCustomDirectory() {
        let name = customDirectoryName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty else { return }
        excludes.directoryNames.insert(name)
        if BackupSyncExcludes.defaultDirectoryNames.contains(name) {
            enabledDefaultDirs.insert(name)
        }
        customDirectoryName = ""
        // onChange(excludes) persists
    }

    private func persistPrefs() {
        prefs.clampSyncWorkers()
        model.textSize = prefs.textSize
        do {
            try prefs.save()
            if prefs.proxyMode != .custom {
                CredentialStore.delete(account: AppIdentifiers.proxyPasswordAccount, useAccessGroup: true)
                CredentialStore.delete(account: AppIdentifiers.proxyPasswordAccount, useAccessGroup: false)
            }
            statusMessage = "Saved. Bandwidth applies live to a running Sync; workers need the next Sync; proxy needs Reconnect/Unlock."
        } catch {
            statusMessage = "Save failed: \(error.localizedDescription)"
        }
    }

    private func persistExcludes() {
        var snapshot = excludes
        var dirs = snapshot.directoryNames.subtracting(BackupSyncExcludes.defaultDirectoryNames)
        dirs.formUnion(enabledDefaultDirs)
        snapshot.directoryNames = dirs
        BackupSyncExcludesStore(excludes: snapshot).save()
        statusMessage = "Saved. Excludes apply on the next Sync run."
    }

    private func persistProxyPassword() {
        do {
            if prefs.proxyMode == .custom, !proxyPassword.isEmpty {
                try CredentialStore.saveSharedOrLocal(
                    proxyPassword,
                    account: AppIdentifiers.proxyPasswordAccount
                )
            }
            if prefs.proxyMode != .custom {
                CredentialStore.delete(account: AppIdentifiers.proxyPasswordAccount, useAccessGroup: true)
                CredentialStore.delete(account: AppIdentifiers.proxyPasswordAccount, useAccessGroup: false)
            }
            statusMessage = "Saved. Reconnect/Unlock for proxy."
        } catch {
            statusMessage = "Proxy password save failed: \(error.localizedDescription)"
        }
    }
}

/// Wrapping checkbox grid for toggleable exclude names.
/// Width-bounded adaptive columns so chips wrap instead of one jammed row.
private struct FlowChips: View {
    let items: [String]
    let isOn: (String) -> Bool
    let toggle: (String) -> Void

    private let columns = [
        GridItem(.adaptive(minimum: 110, maximum: 220), spacing: 8, alignment: .leading)
    ]

    var body: some View {
        LazyVGrid(columns: columns, alignment: .leading, spacing: 8) {
            ForEach(items, id: \.self) { item in
                Toggle(item, isOn: Binding(
                    get: { isOn(item) },
                    set: { _ in toggle(item) }
                ))
                .toggleStyle(.checkbox)
                .appFont(.caption)
                .frame(maxWidth: .infinity, alignment: .leading)
                .lineLimit(1)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}
