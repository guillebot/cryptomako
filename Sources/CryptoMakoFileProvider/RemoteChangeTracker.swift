import CryptoMakoShared
import CryptoMakoVault
import FileProvider
import Foundation
import OSLog

/// Detects changes made on the remote by other devices and feeds them to
/// fileproviderd through the working set (the only change channel a replicated
/// extension has). See `RemoteChangeLedger` / `RemotePollPolicy`.
actor RemoteChangeTracker {
    private let domain: NSFileProviderDomain
    private let url: URL?
    private var ledger: RemoteChangeLedger
    private var policy = RemotePollPolicy()
    private var lastPassAt: Date?
    private var passRunning = false
    private var pollTask: Task<Void, Never>?

    init(domain: NSFileProviderDomain, url: URL?) {
        self.domain = domain
        self.url = url
        if let loaded = RemoteChangeLedger.load(from: url) {
            ledger = loaded
        } else {
            ledger = RemoteChangeLedger()
            ledger.save(to: url)
        }
    }

    var anchor: Data { ledger.anchor }
    var pollInterval: TimeInterval { policy.interval }

    func anchorKind(_ anchor: Data) -> RemoteChangeLedger.AnchorKind { ledger.kind(of: anchor) }

    // MARK: Finder activity

    /// A folder was enumerated from scratch: this is now exactly what the system has.
    func recordEnumeration(dirId: String, containerId: NSFileProviderItemIdentifier, items: [NSFileProviderItem]) {
        ledger.record(dirId: dirId, containerId: containerId.rawValue, children: Self.children(of: items), at: Date())
        policy.noteActivity()
        ledger.save(to: url)
    }

    /// `containerId`: exact identifier Finder knows this folder under (directory
    /// lookups); lets an evicted folder be re-added with the right parent.
    func touch(dirId: String, containerId: NSFileProviderItemIdentifier? = nil) {
        if ledger.touch(dirId: dirId, containerId: containerId?.rawValue, at: Date()) {
            // A re-added folder must survive an extension restart before the next poll.
            ledger.save(to: url)
        }
    }

    // MARK: Seeding (upgrade from <= 1.2.8, lost ledger)

    /// True once per ledger: the caller asks fileproviderd to re-import the domain so
    /// every folder it shows is enumerated again (and recorded here).
    func claimSeeding(anchorKind: RemoteChangeLedger.AnchorKind) -> Bool {
        if anchorKind == .otherEpoch, ledger.seeded {
            log.info?.notice("remote changes: working-set anchor is from another ledger; re-importing")
            ledger.seeded = false
        }
        guard !ledger.seeded else { return false }
        ledger.seeded = true
        ledger.save(to: url)
        return true
    }

    func scheduleReimport() {
        let domain = self.domain
        Task.detached {
            try? await Task.sleep(nanoseconds: 2_000_000_000)
            do {
                try await NSFileProviderManager(for: domain)?.reimportItems(below: .rootContainer)
                log.info?.notice("remote changes: asked the system to re-import the domain (ledger seeding)")
            } catch {
                log.error?.error("remote changes: reimportItems failed: \(LogRedaction.describe(error), privacy: .public)")
            }
        }
    }

    // MARK: Poll passes

    struct PassPlan: Sendable {
        let directories: [KnownDirectory]
        let startedAt: Date
    }

    func beginPass(force: Bool) -> PassPlan? {
        guard !passRunning else { return nil }
        let elapsed = lastPassAt.map { Date().timeIntervalSince($0) }
        guard RemotePollPolicy.shouldRun(elapsedSinceLastPass: elapsed, force: force) else { return nil }
        passRunning = true
        let now = Date()
        ledger.restoreTopLevelDirectories(at: now)
        lastPassAt = now
        return PassPlan(directories: ledger.directoriesToPoll(), startedAt: now)
    }

    /// Commits what was just reported. Returns the anchor to hand to the system.
    func endPass(
        listed: [String: (containerId: String, children: [String: String])],
        forgotten: Set<String>,
        changed: Bool,
        failures: Int,
        startedAt: Date
    ) -> Data {
        for (dirId, entry) in listed {
            // An enumeration that finished after this pass started is newer truth.
            if let existing = ledger.dirs[dirId], existing.listedAt > startedAt { continue }
            ledger.record(dirId: dirId, containerId: entry.containerId, children: entry.children, at: startedAt)
        }
        ledger.forget(dirIds: forgotten)
        if changed { ledger.seq += 1 }
        policy.note(changed ? .changed : (failures > 0 && listed.isEmpty ? .failed : .unchanged))
        passRunning = false
        ledger.save(to: url)
        return ledger.anchor
    }

    func abortPass() {
        passRunning = false
        policy.note(.failed)
    }

    /// Single-folder diff (per-container `enumerateChanges`, rarely called).
    func known(dirId: String) -> [String: String]? { ledger.dirs[dirId]?.children }

    // MARK: Timer

    /// While the extension process lives, ask fileproviderd for working-set changes
    /// every `policy.interval`. The app's 60 s ping covers a suspended extension.
    func startPolling() {
        guard pollTask == nil else { return }
        let domain = self.domain
        pollTask = Task { [weak self] in
            while !Task.isCancelled {
                let seconds = await self?.pollInterval ?? RemotePollPolicy.idleInterval
                try? await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
                if Task.isCancelled { return }
                guard self != nil else { return }
                try? await NSFileProviderManager(for: domain)?.signalEnumerator(for: .workingSet)
            }
        }
    }

    func stopPolling() {
        pollTask?.cancel()
        pollTask = nil
    }

    // MARK: Helpers

    static func children(of items: [NSFileProviderItem]) -> [String: String] {
        var out: [String: String] = [:]
        for item in items { out[item.itemIdentifier.rawValue] = version(of: item) }
        return out
    }

    static func version(of item: NSFileProviderItem) -> String {
        if item.contentType == .folder {
            return RemoteChangeDiff.directoryVersion(name: item.filename)
        }
        let eTag = item.itemVersion.map { String(decoding: $0.contentVersion, as: UTF8.self) }
        let size = (item.documentSize ?? nil)?.int64Value
        return RemoteChangeDiff.fileVersion(name: item.filename, eTag: eTag, size: size)
    }
}

/// Lists the folders the system knows, diffs them against the ledger and returns
/// what to report. Shared by the working-set and per-folder enumerators.
enum RemoteChangePass {
    struct Result {
        var updated: [NSFileProviderItem] = []
        var deleted: [NSFileProviderItemIdentifier] = []
        var listed: [String: (containerId: String, children: [String: String])] = [:]
        var forgotten = Set<String>()
        var failures = 0
        var changed: Bool { !updated.isEmpty || !deleted.isEmpty }
    }

    static func run(directories: [KnownDirectory], index: VaultIndex) async -> Result {
        var result = Result()
        // One fresh DirectoryIndex per pass: nothing cached from before.
        await index.invalidateListing()
        for dir in directories {
            if Task.isCancelled { break }
            let container = dir.dirId.isEmpty ? NSFileProviderItemIdentifier.rootContainer : NSFileProviderItemIdentifier(dir.containerId)
            let nodes: [VaultNode]
            do {
                nodes = try await index.children(of: dir.dirId)
            } catch {
                result.failures += 1
                continue
            }
            let items = VaultEnumerator.items(for: nodes, dirId: dir.dirId, containerIdentifier: container)
            let current = RemoteChangeTracker.children(of: items)
            let diff = RemoteChangeDiff.diff(known: dir.children, current: current)
            result.listed[dir.dirId] = (container.rawValue, current)
            guard !diff.isEmpty else { continue }
            let up = Set(diff.upserted)
            result.updated.append(contentsOf: items.filter { up.contains($0.itemIdentifier.rawValue) })
            for raw in diff.deleted {
                let id = NSFileProviderItemIdentifier(raw)
                result.deleted.append(id)
                if case .directory(let childDirId, _)? = ItemID.parse(id) {
                    result.forgotten.insert(childDirId)
                }
            }
        }
        return result
    }

    /// Deletes first (a remote rename can reuse a name), then adds/updates, in batches.
    static func report(_ result: Result, to observer: NSFileProviderChangeObserver) {
        var i = 0
        while i < result.deleted.count {
            observer.didDeleteItems(withIdentifiers: Array(result.deleted[i..<min(i + 500, result.deleted.count)]))
            i += 500
        }
        i = 0
        while i < result.updated.count {
            observer.didUpdate(Array(result.updated[i..<min(i + 500, result.updated.count)]))
            i += 500
        }
    }
}
