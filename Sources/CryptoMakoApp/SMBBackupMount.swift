import AppKit
import CryptoMakoShared
import Darwin
import Foundation
import NetFS
import Network
import OSLog

/// Mount / remount SMB Backup Sync sources via macOS (`NetFS` / `NSWorkspace` / `/Volumes`), never an embedded SMB client.
enum SMBBackupMount {
    enum MountError: Error, LocalizedError {
        case invalidURL(String)
        case mountFailed(String)
        case mountTimedOut(String)
        case volumeUnavailable(String)
        case volumeLost(String)
        case missingCredentials
        case bookmarkFailed
        /// NetFS returned a non-zero status (kept raw so callers can classify it).
        case netFS(Int32)
        case shareNotFound(share: String, host: String)
        case authFailed(share: String, host: String)
        case serverUnreachable(host: String, detail: String)

        var errorDescription: String? {
            switch self {
            case .invalidURL(let s):
                return s
            case .mountFailed(let s):
                return "Could not mount SMB share: \(s)"
            case .mountTimedOut(let s):
                return "Timed out waiting for SMB mount: \(s). Complete the system Connect dialog (or mount in Finder), check Local Network privacy for CryptoMako, then retry. Nothing was added."
            case .volumeUnavailable(let s):
                return "SMB source unavailable: \(s). Mount the share and retry Sync (fail-closed — nothing was treated as an empty tree)."
            case .volumeLost(let s):
                return "SMB volume disappeared during Sync: \(s). Sync stopped fail-closed (no wipe / no silent empty-tree success)."
            case .missingCredentials:
                return "SMB password not found in Keychain. Remove the source and add it again."
            case .bookmarkFailed:
                return "Could not create a security-scoped bookmark for the mounted SMB path."
            case .netFS(let status):
                return "Could not mount SMB share: \(SMBBackupMount.netFSStatusDescription(status))"
            case .shareNotFound(let share, let host):
                return "The share \"\(share)\" was not found on \(host). Check the share name (smb://server/share). Nothing was added."
            case .authFailed(let share, let host):
                return "\(host) rejected the sign-in for \"\(share)\". Check the username, the password and that this account can open the share. Nothing was added."
            case .serverUnreachable(let host, let detail):
                return "Can't reach \(host) to mount the share (\(detail)). Check the server address and that it is on this network. Nothing was added."
            }
        }
    }

    private static let log = CMLog(category: "smb-backup")

    /// How long to wait for `/Volumes` after opening `smb://` via the system UI.
    private static let systemConnectPollTimeout: TimeInterval = 40
    /// Add-share flow: cancellable wait for macOS Connect to Server.
    static let addSystemConnectTimeoutSeconds = 40
    private static let systemConnectPollInterval: TimeInterval = 0.5

    // MARK: - Public API

    /// Ensure an SMB `BackupSource` is mounted and reachable. Updates `path` / `bookmarkData` in place when remounted.
    @discardableResult
    static func ensureMounted(_ source: inout BackupSource) throws -> URL {
        guard source.kind == .smb else {
            let url = URL(fileURLWithPath: source.path, isDirectory: true)
            guard isReachableDirectory(url) else {
                throw MountError.volumeUnavailable(source.path)
            }
            return url
        }

        let smb = try normalizedSMBURL(from: source)
        if let existing = tryResolveExisting(source: source) {
            source.path = existing.path
            if source.bookmarkData == nil {
                source.bookmarkData = makeBookmark(for: existing)
            }
            return existing
        }

        let password = try loadPassword(for: source)
        // Remount may show system Connect UI (AllowUI / NSWorkspace) but always with a poll timeout — never wait forever.
        let mounted = try mount(
            smbURLString: smb,
            username: source.smbUsername,
            password: password,
            allowSystemUI: true
        )
        // Prefer keeping a deeper previously-picked path when it still exists under the remounted volume.
        if source.path.hasPrefix("/Volumes/"),
           isReachableDirectory(URL(fileURLWithPath: source.path, isDirectory: true)),
           mountIdentityMatchesSource(
               url: URL(fileURLWithPath: source.path, isDirectory: true),
               source: source
           )
        {
            let kept = URL(fileURLWithPath: source.path, isDirectory: true)
            source.bookmarkData = makeBookmark(for: kept) ?? source.bookmarkData
            source.smbURL = smb
            log.info?.info("SMB remounted \(smb, privacy: .private(mask: .hash)); kept path \(kept.path, privacy: .private(mask: .hash))")
            return kept
        }
        source.path = mounted.path
        source.smbURL = smb
        source.bookmarkData = makeBookmark(for: mounted) ?? source.bookmarkData
        log.info?.info("SMB mounted \(smb, privacy: .private(mask: .hash)) → \(mounted.path, privacy: .private(mask: .hash))")
        return mounted
    }

    /// Mount an SMB share using OS NetFS first (silent NoUI), then AllowUI / system Connect UI as needed.
    /// - Parameter allowSystemUI: When true, fall back to NetFS AllowUI and `NSWorkspace.open(smb://…)` with polling.
    static func mount(
        smbURLString: String,
        username: String?,
        password: String,
        allowSystemUI: Bool = true
    ) throws -> URL {
        let normalized = try SMBSourceURL.normalize(smbURLString)

        if let existing = findExistingMount(forSMBURL: normalized) {
            log.info?.info("SMB already mounted \(normalized, privacy: .private(mask: .hash)) → \(existing.path, privacy: .private(mask: .hash))")
            return existing
        }

        let user = (username?.trimmingCharacters(in: .whitespacesAndNewlines)).flatMap { $0.isEmpty ? nil : $0 }

        // 1) Silent remount with Keychain credentials (no system auth sheet).
        var lastError: Error?
        do {
            return try netFSMountReturningURL(
                normalized: normalized,
                username: user,
                password: password,
                uiOption: kNAUIOptionNoUI
            )
        } catch {
            lastError = error
            log.info?.info("NetFS NoUI mount failed: \(error.localizedDescription, privacy: .private(mask: .hash))")
            if case MountError.netFS(let status) = error {
                let kind = SMBNetFSStatus.classify(status, passwordProvided: !password.isEmpty)
                if kind == .shareNotFound || kind == .unreachable,
                   let target = try? SMBAddTarget.parse(normalized)
                {
                    throw clearAddError(kind: kind, status: status, target: target) ?? error
                }
            }
        }

        if allowSystemUI {
            // 2) Allow macOS auth / Local Network UI.
            do {
                return try netFSMountReturningURL(
                    normalized: normalized,
                    username: user,
                    password: password,
                    uiOption: kNAUIOptionAllowUI
                )
            } catch {
                lastError = error
                log.info?.info("NetFS AllowUI mount failed: \(error.localizedDescription, privacy: .private(mask: .hash))")
            }

            // 3) Open smb:// via Finder/system Connect UI, then poll /Volumes (bounded timeout).
            do {
                return try openViaSystemConnectAndWait(
                    normalized: normalized,
                    username: user
                )
            } catch {
                lastError = error
                log.info?.info("System connect poll failed: \(error.localizedDescription, privacy: .private(mask: .hash))")
            }
        }

        if let lastError {
            throw lastError
        }
        throw MountError.mountFailed("Unknown SMB mount failure.")
    }

    static func makeBookmark(for url: URL) -> Data? {
        try? url.bookmarkData(
            options: [.withSecurityScope],
            includingResourceValuesForKeys: nil,
            relativeTo: nil
        )
    }

    static func resolveBookmark(_ data: Data) -> URL? {
        var stale = false
        guard let url = try? URL(
            resolvingBookmarkData: data,
            options: [.withSecurityScope, .withoutUI],
            relativeTo: nil,
            bookmarkDataIsStale: &stale
        ) else {
            return nil
        }
        _ = url.startAccessingSecurityScopedResource()
        return url
    }

    /// Fail-closed probe used during Sync (start + mid-run).
    static func assertSourceReachable(path: String, isSMB: Bool, expectedSMBURL: String? = nil) throws {
        let url = URL(fileURLWithPath: path, isDirectory: true)
        guard isReachableDirectory(url) else {
            if isSMB || path.hasPrefix("/Volumes/") {
                throw MountError.volumeLost(path)
            }
            throw MountError.volumeUnavailable(path)
        }
        if isSMB {
            guard let expectedSMBURL,
                  let identity = mountIdentity(at: url),
                  SMBVolumeNameMatch.mountMatches(
                      volumeLeaf: identity.volumeLeaf,
                      isLocal: identity.isLocal,
                      mountedFrom: identity.mountedFrom,
                      expectedSMBURL: expectedSMBURL
                  )
            else {
                throw MountError.volumeLost(path)
            }
        } else if looksLikeNetworkVolume(url) {
            // Touch volume metadata — if the share dropped, this fails even if the path string lingers briefly.
            let keys: Set<URLResourceKey> = [.volumeNameKey, .volumeIsLocalKey, .volumeUUIDStringKey]
            do {
                let values = try url.resourceValues(forKeys: keys)
                if values.volumeName == nil && values.volumeUUIDString == nil {
                    throw MountError.volumeLost(path)
                }
            } catch let err as MountError {
                throw err
            } catch {
                throw MountError.volumeLost("\(path) (\(error.localizedDescription))")
            }
        }
    }

    static func looksLikeNetworkVolume(_ url: URL) -> Bool {
        let values = try? url.resourceValues(forKeys: [.volumeIsLocalKey])
        if values?.volumeIsLocal == false { return true }
        // SMB mounts land under /Volumes (alongside removable disks); treat as network-ish for fail-closed.
        return url.path.hasPrefix("/Volumes/")
    }

    static func savePassword(_ password: String, for source: BackupSource) throws {
        try CredentialStore.saveSharedOrLocal(password, account: source.smbPasswordKeychainAccount)
    }

    static func deletePassword(for source: BackupSource) {
        CredentialStore.delete(account: source.smbPasswordKeychainAccount, useAccessGroup: true)
        CredentialStore.delete(account: source.smbPasswordKeychainAccount, useAccessGroup: false)
    }

    static func loadPassword(for source: BackupSource) throws -> String {
        do {
            return try CredentialStore.readSharedOrLocal(account: source.smbPasswordKeychainAccount)
        } catch {
            throw MountError.missingCredentials
        }
    }

    /// Present an in-app folder picker rooted at the mounted volume.
    /// Returns nil if the user cancels or picks a path outside the mounted volume
    /// (including via symlink escape). Caller must not add an outside path.
    static func pickFolderUnderMountedShare(
        startingAt mounted: URL,
        message: String = "Choose the share root or a subfolder to sync."
    ) -> URL? {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        panel.canCreateDirectories = false
        panel.directoryURL = mounted
        panel.message = message
        panel.prompt = "Use this folder"
        panel.title = "SMB folder"
        guard panel.runModal() == .OK, let url = panel.url else { return nil }
        guard MountedSharePathGuard.isInsideMountedVolume(
            candidatePath: url.path,
            volumeRootPath: mounted.path,
            resolveSymlinks: true
        ) else {
            log.error?.error("SMB folder picker rejected path outside mounted volume")
            return nil
        }
        return url
    }

    // MARK: - Internals

    private static func normalizedSMBURL(from source: BackupSource) throws -> String {
        if let smb = source.smbURL, !smb.isEmpty {
            return try SMBSourceURL.normalize(smb)
        }
        throw MountError.invalidURL("SMB source is missing smb:// URL.")
    }

    private static func tryResolveExisting(source: BackupSource) -> URL? {
        if let data = source.bookmarkData,
           let url = resolveBookmark(data),
           isReachableDirectory(url),
           mountIdentityMatchesSource(url: url, source: source)
        {
            return url
        }
        let pathURL = URL(fileURLWithPath: source.path, isDirectory: true)
        if isReachableDirectory(pathURL), mountIdentityMatchesSource(url: pathURL, source: source) {
            return pathURL
        }
        if let smb = source.smbURL, let existing = try? findExistingMount(forSMBURL: SMBSourceURL.normalize(smb)) {
            return existing
        }
        return nil
    }

    private static func isReachableDirectory(_ url: URL) -> Bool {
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir), isDir.boolValue else {
            return false
        }
        return true
    }

    private static func mountIdentityMatchesSource(url: URL, source: BackupSource) -> Bool {
        guard source.isSMB else { return true }
        guard let expected = source.smbURL,
              let identity = mountIdentity(at: url)
        else {
            return false
        }
        return SMBVolumeNameMatch.mountMatches(
            volumeLeaf: identity.volumeLeaf,
            isLocal: identity.isLocal,
            mountedFrom: identity.mountedFrom,
            expectedSMBURL: expected
        )
    }

    private static func mountIdentity(
        at url: URL
    ) -> (volumeLeaf: String, isLocal: Bool, mountedFrom: String)? {
        var info = statfs()
        guard statfs(url.path, &info) == 0 else { return nil }
        let mountedFrom = withUnsafePointer(to: &info.f_mntfromname) {
            $0.withMemoryRebound(to: CChar.self, capacity: Int(MNAMELEN)) {
                String(cString: $0)
            }
        }
        let mountedOn = withUnsafePointer(to: &info.f_mntonname) {
            $0.withMemoryRebound(to: CChar.self, capacity: Int(MNAMELEN)) {
                String(cString: $0)
            }
        }
        let isLocal = (info.f_flags & UInt32(MNT_LOCAL)) != 0
        return (URL(fileURLWithPath: mountedOn).lastPathComponent, isLocal, mountedFrom)
    }

    /// Best-effort match of an already-mounted share under `/Volumes`.
    static func findExistingMount(forSMBURL smb: String) -> URL? {
        let share = SMBSourceURL.shareName(from: smb)?.lowercased()
        let volumes = URL(fileURLWithPath: "/Volumes", isDirectory: true)
        guard let contents = try? FileManager.default.contentsOfDirectory(
            at: volumes,
            includingPropertiesForKeys: [.isDirectoryKey, .volumeIsLocalKey],
            options: [.skipsHiddenFiles]
        ) else {
            return nil
        }
        for item in contents {
            var isDir: ObjCBool = false
            guard FileManager.default.fileExists(atPath: item.path, isDirectory: &isDir), isDir.boolValue else {
                continue
            }
            if let share {
                let leaf = item.lastPathComponent
                guard let identity = mountIdentity(at: item) else { continue }
                if SMBVolumeNameMatch.mountMatches(
                    volumeLeaf: leaf,
                    isLocal: identity.isLocal,
                    mountedFrom: identity.mountedFrom,
                    expectedSMBURL: smb
                ) {
                    return item
                }
            }
        }
        return nil
    }

    /// NetFS mount that returns the mount URL on success.
    private static func netFSMountReturningURL(
        normalized: String,
        username: String?,
        password: String,
        uiOption: String
    ) throws -> URL {
        guard let cfURL = CFURLCreateWithString(nil, normalized as CFString, nil) else {
            throw MountError.invalidURL("Invalid SMB URL after normalize.")
        }

        let openOptions = NSMutableDictionary()
        openOptions[kNAUIOptionKey] = uiOption

        let mountOptions = NSMutableDictionary()
        mountOptions[kNetFSMountAtMountDirKey] = kCFBooleanTrue

        var mountpoints: Unmanaged<CFArray>?
        let status = NetFSMountURLSync(
            cfURL,
            nil,
            username as CFString?,
            password as CFString,
            openOptions,
            mountOptions,
            &mountpoints
        )

        if status == 0 {
            if let array = mountpoints?.takeRetainedValue() as? [String],
               let first = array.first,
               !first.isEmpty {
                let mounted = URL(fileURLWithPath: first, isDirectory: true)
                guard let identity = mountIdentity(at: mounted),
                      SMBVolumeNameMatch.mountMatches(
                          volumeLeaf: identity.volumeLeaf,
                          isLocal: identity.isLocal,
                          mountedFrom: identity.mountedFrom,
                          expectedSMBURL: normalized
                      )
                else {
                    throw MountError.mountFailed("Mounted volume identity did not match the requested SMB share.")
                }
                return mounted
            }
            if let existing = findExistingMount(forSMBURL: normalized) {
                return existing
            }
            throw MountError.mountFailed("NetFS returned no mount point.")
        }

        // Already mounted can surface as non-zero with the volume present.
        if let existing = findExistingMount(forSMBURL: normalized) {
            return existing
        }

        throw MountError.netFS(status)
    }

    // MARK: - Add-share flow (async, cancellable, never on the main thread)

    /// Map a classified NetFS failure to a clear error. Nil means "let the caller decide".
    static func clearAddError(kind: SMBMountFailureKind, status: Int32, target: SMBAddTarget) -> Error? {
        switch kind {
        case .shareNotFound:
            return MountError.shareNotFound(share: target.share, host: target.host)
        case .authFailed:
            return MountError.authFailed(share: target.share, host: target.host)
        case .unreachable:
            return MountError.serverUnreachable(host: target.host, detail: netFSStatusDescription(status))
        case .cancelled:
            return CancellationError()
        case .notSupported, .other:
            return MountError.netFS(status)
        case .needsSystemConnectUI:
            return nil
        }
    }

    /// Quick TCP reachability check of the SMB port (Network.framework, short timeout).
    static func preflight(
        host: String,
        port: Int,
        timeout: TimeInterval = SMBPreflight.defaultTimeout
    ) async -> SMBPreflightOutcome {
        guard (1...65535).contains(port), let nwPort = NWEndpoint.Port(rawValue: UInt16(port)) else {
            return .inconclusive
        }
        let probe = PreflightProbe(host: host, port: nwPort)
        return await withTaskCancellationHandler {
            await probe.run(timeout: timeout)
        } onCancel: {
            probe.finish(.inconclusive)
        }
    }

    /// One-shot TCP connect used by preflight. Resumes exactly once.
    private final class PreflightProbe: @unchecked Sendable {
        private let connection: NWConnection
        private let queue = DispatchQueue(label: "net.gschimmel.cryptomako.smb-preflight")
        private let lock = NSLock()
        private var continuation: CheckedContinuation<SMBPreflightOutcome, Never>?
        private var done = false

        init(host: String, port: NWEndpoint.Port) {
            connection = NWConnection(host: NWEndpoint.Host(host), port: port, using: .tcp)
        }

        func run(timeout: TimeInterval) async -> SMBPreflightOutcome {
            await withCheckedContinuation { (cont: CheckedContinuation<SMBPreflightOutcome, Never>) in
                lock.lock()
                if done {
                    lock.unlock()
                    cont.resume(returning: .inconclusive)
                    return
                }
                continuation = cont
                lock.unlock()
                connection.stateUpdateHandler = { [weak self] state in
                    guard let self else { return }
                    switch state {
                    case .ready:
                        self.finish(.reachable)
                    case .waiting(let error), .failed(let error):
                        self.finish(self.classify(error))
                    default:
                        break
                    }
                }
                connection.start(queue: queue)
                queue.asyncAfter(deadline: .now() + timeout) { [weak self] in
                    self?.finish(SMBPreflight.classify(posixErrno: nil, timedOut: true))
                }
            }
        }

        private func classify(_ error: NWError) -> SMBPreflightOutcome {
            var lnDenied = false
            if #available(macOS 14.0, *) {
                lnDenied = connection.currentPath?.unsatisfiedReason == .localNetworkDenied
            }
            switch error {
            case .posix(let code):
                return SMBPreflight.classify(posixErrno: code.rawValue, localNetworkDenied: lnDenied)
            case .dns(let dnsError):
                // -65570 = kDNSServiceErr_PolicyDenied (Local Network privacy), not a bad name.
                if dnsError == -65570 { return .inconclusive }
                return SMBPreflight.classify(posixErrno: nil, dnsFailed: true, localNetworkDenied: lnDenied)
            default:
                return .inconclusive
            }
        }

        func finish(_ outcome: SMBPreflightOutcome) {
            lock.lock()
            if done {
                lock.unlock()
                return
            }
            done = true
            let cont = continuation
            continuation = nil
            lock.unlock()
            connection.stateUpdateHandler = nil
            connection.cancel()
            cont?.resume(returning: outcome)
        }
    }

    /// Mount for "Add SMB share": NetFS (no UI) off the main thread, then — only when credentials are
    /// needed — macOS Connect to Server with a short, cancellable wait. Cancelling returns at once;
    /// an uninterruptible NetFS call keeps running in the background and its late result is ignored.
    static func mountForAdd(
        target: SMBAddTarget,
        username: String?,
        password: String,
        onPhase: @escaping @Sendable (SMBAddPhase) -> Void
    ) async throws -> URL {
        let normalized = target.normalized
        if let existing = try await SMBCancellable.run({ findExistingMount(forSMBURL: normalized) }) {
            log.info?.info("SMB already mounted \(normalized, privacy: .private(mask: .hash))")
            return existing
        }
        let user = (username?.trimmingCharacters(in: .whitespacesAndNewlines)).flatMap { $0.isEmpty ? nil : $0 }

        do {
            return try await SMBCancellable.run {
                try netFSMountReturningURL(
                    normalized: normalized,
                    username: user,
                    password: password,
                    uiOption: kNAUIOptionNoUI
                )
            }
        } catch MountError.netFS(let status) {
            let kind = SMBNetFSStatus.classify(status, passwordProvided: !password.isEmpty)
            log.info?.info("NetFS NoUI add-mount failed status=\(status) kind=\(String(describing: kind), privacy: .public)")
            if let clear = clearAddError(kind: kind, status: status, target: target) {
                throw clear
            }
        }

        // Auth needed: let macOS Connect to Server ask, but keep the wait short and cancellable.
        try Task.checkCancellation()
        let seconds = addSystemConnectTimeoutSeconds
        onPhase(.waitingForSystemConnect(seconds: seconds))
        let openURL = connectURL(normalized: normalized, username: user)
        log.info?.info("Opening system SMB connect UI for \(openURL.absoluteString, privacy: .private(mask: .hash))")
        let opened = await MainActor.run { NSWorkspace.shared.open(openURL) }
        guard opened else {
            throw MountError.mountFailed(
                "Could not open \(openURL.absoluteString). Check Local Network privacy for CryptoMako, or use Finder → Go → Connect to Server."
            )
        }
        do {
            return try await SMBMountPoller.waitForMount(
                timeout: .seconds(seconds),
                interval: .milliseconds(500),
                check: { try? await SMBCancellable.run { findExistingMount(forSMBURL: normalized) } }
            )
        } catch is SMBMountPoller.TimedOut {
            throw MountError.mountTimedOut(normalized)
        }
    }



    /// Open `smb://[user@]host/share…` so macOS shows Connect to Server UI, then poll `/Volumes`.
    private static func openViaSystemConnectAndWait(normalized: String, username: String?) throws -> URL {
        if let existing = findExistingMount(forSMBURL: normalized) {
            return existing
        }

        let openURL = connectURL(normalized: normalized, username: username)
        log.info?.info("Opening system SMB connect UI for \(openURL.absoluteString, privacy: .private(mask: .hash))")
        let opened = NSWorkspace.shared.open(openURL)
        if !opened {
            throw MountError.mountFailed(
                "Could not open \(openURL.absoluteString). Check Local Network privacy for CryptoMako, or use Finder → Go → Connect to Server."
            )
        }

        let deadline = Date().addingTimeInterval(systemConnectPollTimeout)
        while Date() < deadline {
            if let existing = findExistingMount(forSMBURL: normalized) {
                log.info?.info("System connect mounted \(normalized, privacy: .private(mask: .hash)) → \(existing.path, privacy: .private(mask: .hash))")
                return existing
            }
            Thread.sleep(forTimeInterval: systemConnectPollInterval)
        }

        throw MountError.mountTimedOut(normalized)
    }

    /// Build an `smb://` URL suitable for `NSWorkspace.open` (username optional; never embed password).
    static func connectURL(normalized: String, username: String?) -> URL {
        SMBSourceURL.connectURL(normalized: normalized, username: username)
    }

    static func netFSStatusDescription(_ status: Int32) -> String {
        // Common NetFS / errno-ish codes.
        switch status {
        case Int32(EPERM):
            return "Operation not permitted (EPERM / status \(status)). Grant CryptoMako Local Network access in System Settings → Privacy & Security, and complete the system Connect to Server prompt if it appears (or mount once in Finder)."
        case Int32(EAUTH), -1:
            return "authentication failed (status \(status))"
        case Int32(ENOENT):
            return "share not found (status \(status))"
        case Int32(ENOTSUP):
            return "SMB mount not supported (status \(status))"
        case Int32(ETIMEDOUT):
            return "timed out contacting server (status \(status))"
        default:
            let msg = String(cString: strerror(status))
            var text = "status \(status): \(msg)"
            if status == 1 {
                // errno 1 is EPERM on Darwin — NetFS often returns raw 1.
                text += ". If this is EPERM: check Local Network privacy for CryptoMako; the system Connect UI may appear on retry."
            }
            return text
        }
    }
}
