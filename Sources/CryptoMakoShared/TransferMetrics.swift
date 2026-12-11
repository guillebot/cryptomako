import Foundation

public struct TransferFailure: Codable, Equatable, Identifiable, Sendable {
    public enum Status: String, Codable, Sendable {
        case unresolved
        case resolved
    }

    public var id: UUID
    public var runID: UUID?
    public var sourceID: String?
    public var path: String
    public var timestamp: Date
    public var category: String
    public var operation: String
    public var attempts: Int
    public var retryable: Bool
    public var status: Status
    public var resolvedAt: Date?
    public var message: String

    public init(
        id: UUID = UUID(),
        runID: UUID?,
        sourceID: String?,
        path: String,
        timestamp: Date = Date(),
        category: String,
        operation: String,
        attempts: Int,
        retryable: Bool,
        status: Status = .unresolved,
        resolvedAt: Date? = nil,
        message: String
    ) {
        self.id = id
        self.runID = runID
        self.sourceID = sourceID
        self.path = path
        self.timestamp = timestamp
        self.category = category
        self.operation = operation
        self.attempts = attempts
        self.retryable = retryable
        self.status = status
        self.resolvedAt = resolvedAt
        self.message = message
    }
}

/// Cross-process transfer stats (host app ↔ File Provider) via the App Group.
///
/// Counts **remote** ObjectStore commits only (S3 put/get/delete). Local CloudStorage
/// materialization that never reached MinIO must not inflate these numbers.
public struct TransferSnapshot: Codable, Equatable, Sendable {
    public var inFlight: Int
    public var completedPuts: Int
    public var failedPuts: Int
    public var completedDeletes: Int
    public var bytesUploaded: Int64
    public var bytesDownloaded: Int64
    public var currentName: String?
    public var lastError: String?
    public var lastRemoteCommitAt: Date?
    /// Exponentially-smoothed upload rate from recent puts (bytes/sec).
    public var uploadBytesPerSecond: Double
    public var updatedAt: Date
    /// Bounded, local-only diagnostics. Cleartext paths never need to enter OSLog.
    public var failureHistory: [TransferFailure]
    public var latestRunID: UUID?
    public var latestRunStartedAt: Date?
    public var activeRunID: UUID?
    /// Same counters split by vault profile ID (1.2.0+). Puts from an older
    /// extension carry no vault and only count in the totals above.
    public var perVault: [String: VaultTransferCounters]

    public init(
        inFlight: Int,
        completedPuts: Int,
        failedPuts: Int,
        completedDeletes: Int,
        bytesUploaded: Int64,
        bytesDownloaded: Int64,
        currentName: String?,
        lastError: String?,
        lastRemoteCommitAt: Date?,
        uploadBytesPerSecond: Double,
        updatedAt: Date,
        failureHistory: [TransferFailure] = [],
        latestRunID: UUID? = nil,
        latestRunStartedAt: Date? = nil,
        activeRunID: UUID? = nil,
        perVault: [String: VaultTransferCounters] = [:]
    ) {
        self.inFlight = inFlight
        self.completedPuts = completedPuts
        self.failedPuts = failedPuts
        self.completedDeletes = completedDeletes
        self.bytesUploaded = bytesUploaded
        self.bytesDownloaded = bytesDownloaded
        self.currentName = currentName
        self.lastError = lastError
        self.lastRemoteCommitAt = lastRemoteCommitAt
        self.uploadBytesPerSecond = uploadBytesPerSecond
        self.updatedAt = updatedAt
        self.failureHistory = failureHistory
        self.latestRunID = latestRunID
        self.latestRunStartedAt = latestRunStartedAt
        self.activeRunID = activeRunID
        self.perVault = perVault
    }

    public static let empty = TransferSnapshot(
        inFlight: 0,
        completedPuts: 0,
        failedPuts: 0,
        completedDeletes: 0,
        bytesUploaded: 0,
        bytesDownloaded: 0,
        currentName: nil,
        lastError: nil,
        lastRemoteCommitAt: nil,
        uploadBytesPerSecond: 0,
        updatedAt: Date(timeIntervalSince1970: 0),
        failureHistory: [],
        latestRunID: nil,
        latestRunStartedAt: nil,
        activeRunID: nil
    )

    public var unresolvedFailures: [TransferFailure] {
        failureHistory.filter { $0.status == .unresolved }
    }

    public var currentRunUnresolvedFailures: [TransferFailure] {
        guard let latestRunID else { return [] }
        return failureHistory.filter { $0.runID == latestRunID && $0.status == .unresolved }
    }

    public var tooltipLines: [String] {
        var lines = ["CryptoMako — remote transfers"]
        if inFlight > 0 {
            let name = currentName.map { " \($0)" } ?? ""
            lines.append("Uploading:\(name) (\(inFlight) in flight)")
        } else {
            lines.append("Idle (no remote put in flight)")
        }
        lines.append("Uploaded: \(completedPuts) files, \(Self.formatBytes(bytesUploaded))")
        if completedDeletes > 0 {
            lines.append("Deleted: \(completedDeletes) remote objects")
        }
        if failedPuts > 0 {
            lines.append("Failed puts: \(failedPuts)")
        }
        let live = liveUploadBytesPerSecond()
        if live > 0 {
            lines.append("Bandwidth: \(Self.formatRate(live))")
        }
        if let lastError, !lastError.isEmpty {
            lines.append("Last error: \(lastError)")
        }
        return lines
    }

    public var tooltip: String { tooltipLines.joined(separator: "\n") }

    private enum CodingKeys: String, CodingKey {
        case inFlight, completedPuts, failedPuts, completedDeletes
        case bytesUploaded, bytesDownloaded, currentName, lastError
        case lastRemoteCommitAt, uploadBytesPerSecond, updatedAt
        case failureHistory, latestRunID, latestRunStartedAt, activeRunID
        case perVault
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        inFlight = try c.decodeIfPresent(Int.self, forKey: .inFlight) ?? 0
        completedPuts = try c.decodeIfPresent(Int.self, forKey: .completedPuts) ?? 0
        failedPuts = try c.decodeIfPresent(Int.self, forKey: .failedPuts) ?? 0
        completedDeletes = try c.decodeIfPresent(Int.self, forKey: .completedDeletes) ?? 0
        bytesUploaded = try c.decodeIfPresent(Int64.self, forKey: .bytesUploaded) ?? 0
        bytesDownloaded = try c.decodeIfPresent(Int64.self, forKey: .bytesDownloaded) ?? 0
        currentName = try c.decodeIfPresent(String.self, forKey: .currentName)
        lastError = try c.decodeIfPresent(String.self, forKey: .lastError)
        lastRemoteCommitAt = try c.decodeIfPresent(Date.self, forKey: .lastRemoteCommitAt)
        uploadBytesPerSecond = try c.decodeIfPresent(Double.self, forKey: .uploadBytesPerSecond) ?? 0
        updatedAt = try c.decodeIfPresent(Date.self, forKey: .updatedAt)
            ?? Date(timeIntervalSince1970: 0)
        failureHistory = try c.decodeIfPresent([TransferFailure].self, forKey: .failureHistory) ?? []
        latestRunID = try c.decodeIfPresent(UUID.self, forKey: .latestRunID)
        latestRunStartedAt = try c.decodeIfPresent(Date.self, forKey: .latestRunStartedAt)
        activeRunID = try c.decodeIfPresent(UUID.self, forKey: .activeRunID)
        perVault = try c.decodeIfPresent([String: VaultTransferCounters].self, forKey: .perVault) ?? [:]
    }

    // Product units (locked):
    // - File / object sizes → **bytes** (`B` / `KB` / `MB` / `GB` / `TB`, decimal 1000).
    // - Bandwidth / rates → **bits**/s (`bps` / `kbps` / `Mbps` / `Gbps`, decimal 1000).
    // Never show byte rates (`MB/s`) in the UI — that collides with Mbps.

    /// File/object size for Sync / transfer UI. Decimal SI **bytes**.
    /// At or above 1000 GB (1e12 bytes) shows TB with 2 decimal places so large
    /// photo libraries read as e.g. `1.25 TB` instead of `1250.00 GB`.
    public static func formatBytes(_ n: Int64) -> String {
        let abs = Double(Swift.abs(n))
        if abs < 1000 { return "\(n) B" }
        if abs < 1_000_000 { return String(format: "%.1f KB", abs / 1_000) }
        if abs < 1_000_000_000 { return String(format: "%.1f MB", abs / 1_000_000) }
        // Keep GB below 1000 GB; switch to TB at ≥ 1000 * 10^9 bytes.
        if abs < 1_000_000_000_000 { return String(format: "%.2f GB", abs / 1_000_000_000) }
        return String(format: "%.2f TB", abs / 1_000_000_000_000)
    }

    /// Bandwidth for the strip / tooltip / Sync job line.
    /// Input is cleartext **bytes**/s (internal); display is decimal **bits**/s
    /// so it matches the Settings Sync cap (`Mbps`) and ISP-style units.
    public static func formatRate(_ bytesPerSecond: Double) -> String {
        let bits = max(0, bytesPerSecond) * 8
        if bits < 1 { return "0 bps" }
        if bits < 1_000 { return String(format: "%.0f bps", bits) }
        if bits < 1_000_000 { return String(format: "%.1f kbps", bits / 1_000) }
        if bits < 1_000_000_000 { return String(format: "%.1f Mbps", bits / 1_000_000) }
        return String(format: "%.2f Gbps", bits / 1_000_000_000)
    }

    /// Aggregate throughput while puts are busy: completed bytes ÷ wall time since
    /// the busy period began. Prefer `SlidingByteRateMeter` for live UI — a short
    /// inter-completion gap still invents absurd MB/s when used alone.
    public static func busyAverageBytesPerSecond(
        completedBytes: Int64,
        elapsed: TimeInterval,
        minElapsed: TimeInterval = 0.5
    ) -> Double? {
        guard completedBytes > 0, elapsed >= minElapsed, elapsed.isFinite else { return nil }
        return Double(completedBytes) / elapsed
    }

    /// Display rate for the strip / menu.
    ///
    /// - While puts are in flight: keep the last sliding-window average.
    /// - When idle: hide after ~2.5s (avoids a frozen trickle after drain).
    /// Stuck `inFlight` is soft-healed in `TransferMetrics.load` after ~90s.
    public func liveUploadBytesPerSecond(now: Date = Date()) -> Double {
        guard uploadBytesPerSecond > 0 else { return 0 }
        if inFlight > 0 {
            return uploadBytesPerSecond
        }
        if let last = lastRemoteCommitAt, now.timeIntervalSince(last) <= 2.5 {
            return uploadBytesPerSecond
        }
        return 0
    }
}



/// Per-vault slice of the remote transfer counters (cards + menu submenus).
public struct VaultTransferCounters: Codable, Equatable, Sendable {
    public var inFlight: Int = 0
    public var completedPuts: Int = 0
    public var failedPuts: Int = 0
    public var completedDeletes: Int = 0
    public var bytesUploaded: Int64 = 0
    public var bytesDownloaded: Int64 = 0
    public var currentName: String?
    public var lastError: String?
    public var lastRemoteCommitAt: Date?
    public var uploadBytesPerSecond: Double = 0
    public var updatedAt: Date = Date(timeIntervalSince1970: 0)

    public init() {}

    public static let empty = VaultTransferCounters()

    public var isIdle: Bool { inFlight == 0 }

    public func liveUploadBytesPerSecond(now: Date = Date()) -> Double {
        guard uploadBytesPerSecond > 0 else { return 0 }
        if inFlight > 0 { return uploadBytesPerSecond }
        if let last = lastRemoteCommitAt, now.timeIntervalSince(last) <= 2.5 { return uploadBytesPerSecond }
        return 0
    }

    /// One line for a vault card / menu item, e.g. "Uploading photo.jpg (3 in flight)".
    public var statusLine: String {
        if inFlight > 0 {
            let name = currentName.map { " \($0)" } ?? ""
            return "Uploading\(name) (\(inFlight) in flight)"
        }
        return "Idle"
    }

    public var totalsLine: String {
        var s = "Uploaded \(completedPuts) files (\(TransferSnapshot.formatBytes(bytesUploaded)))"
        if bytesDownloaded > 0 { s += " · downloaded \(TransferSnapshot.formatBytes(bytesDownloaded))" }
        if failedPuts > 0 { s += " · \(failedPuts) failed" }
        return s
    }

    private enum CodingKeys: String, CodingKey {
        case inFlight, completedPuts, failedPuts, completedDeletes, bytesUploaded, bytesDownloaded
        case currentName, lastError, lastRemoteCommitAt, uploadBytesPerSecond, updatedAt
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        inFlight = try c.decodeIfPresent(Int.self, forKey: .inFlight) ?? 0
        completedPuts = try c.decodeIfPresent(Int.self, forKey: .completedPuts) ?? 0
        failedPuts = try c.decodeIfPresent(Int.self, forKey: .failedPuts) ?? 0
        completedDeletes = try c.decodeIfPresent(Int.self, forKey: .completedDeletes) ?? 0
        bytesUploaded = try c.decodeIfPresent(Int64.self, forKey: .bytesUploaded) ?? 0
        bytesDownloaded = try c.decodeIfPresent(Int64.self, forKey: .bytesDownloaded) ?? 0
        currentName = try c.decodeIfPresent(String.self, forKey: .currentName)
        lastError = try c.decodeIfPresent(String.self, forKey: .lastError)
        lastRemoteCommitAt = try c.decodeIfPresent(Date.self, forKey: .lastRemoteCommitAt)
        uploadBytesPerSecond = try c.decodeIfPresent(Double.self, forKey: .uploadBytesPerSecond) ?? 0
        updatedAt = try c.decodeIfPresent(Date.self, forKey: .updatedAt) ?? Date(timeIntervalSince1970: 0)
    }
}

extension TransferSnapshot {
    /// Counters for one vault (empty when it has not transferred anything yet).
    public func counters(forVault vaultID: String?) -> VaultTransferCounters {
        guard let vaultID else { return .empty }
        return perVault[vaultID] ?? .empty
    }

    /// Stuck-put heal: a writer that crashed mid-put leaves inFlight > 0 forever.
    mutating func healStaleInFlight(now: Date = Date(), after seconds: TimeInterval = 90) -> Bool {
        var changed = false
        if inFlight > 0, now.timeIntervalSince(updatedAt) > seconds {
            inFlight = 0
            currentName = nil
            uploadBytesPerSecond = 0
            changed = true
        }
        for (key, var v) in perVault where v.inFlight > 0 && now.timeIntervalSince(v.updatedAt) > seconds {
            v.inFlight = 0
            v.currentName = nil
            v.uploadBytesPerSecond = 0
            perVault[key] = v
            changed = true
        }
        return changed
    }
}

/// Cross-process transfer stats. The host app (Backup Sync) and the File
/// Provider extension (Finder uploads) both write `transfer-metrics.json`.
///
/// Each process keeps a queue of pending mutations and, on a debounced persist,
/// takes an `flock` on `transfer-metrics.lock`, re-reads the file, replays its
/// queued mutations on top and writes it back. So neither process overwrites the
/// other's counts (before 1.2.0 the app cached its first read forever and its
/// writes clobbered the extension's). `load()` re-reads the file and replays the
/// still-pending local mutations, so the app sees Finder uploads live.
///
/// Every mutation can carry a vault ID; counters are kept globally and in
/// `perVault[vaultID]`.
public enum TransferMetrics {
    public static let didChangeNotification = Notification.Name("net.gschimmel.cryptomako.transferMetrics")

    private typealias Mutation = (inout TransferSnapshot) -> Void

    private static let lock = NSLock()
    /// Sliding-window rate over recent completions (global and per vault).
    /// Do not reset on live Mbps-cap changes (see SlidingByteRateMeter).
    private static var rateMeter = SlidingByteRateMeter()
    private static var rateBusyBytes: Int64 = 0
    private static var vaultRateMeters: [String: SlidingByteRateMeter] = [:]
    private static var vaultBusyBytes: [String: Int64] = [:]
    /// Last view: disk as of the last read + pending mutations.
    private static var memory: TransferSnapshot?
    private static var pending: [Mutation] = []
    private static var persistPending = false
    private static var notifyPending = false
    private static let maxFailureHistory = 200
    private struct PendingPut {
        let path: String
        let sourceID: String?
        let runID: UUID?
        let operation: String
        let vaultID: String?
    }
    private static var pendingPuts: [UUID: PendingPut] = [:]
    private static let persistQueue = DispatchQueue(label: "net.gschimmel.cryptomako.transfer-metrics.persist")

    /// Tests point this at a temp dir so they never touch the real App Group file.
    public static var directoryOverride: URL? {
        get { lock.lock(); defer { lock.unlock() }; return _directoryOverride }
        set { lock.lock(); _directoryOverride = newValue; memory = nil; pending = []; lock.unlock() }
    }
    private static var _directoryOverride: URL?

    private static var directory: URL? {
        _directoryOverride ?? FileManager.default
            .containerURL(forSecurityApplicationGroupIdentifier: AppIdentifiers.appGroup)
    }
    private static var fileURL: URL? { directory?.appendingPathComponent("transfer-metrics.json") }
    private static var lockURL: URL? { directory?.appendingPathComponent("transfer-metrics.lock") }

    public static func load() -> TransferSnapshot {
        lock.lock()
        defer { lock.unlock() }
        var snap = withFileLock { loadUnlocked() }
        for m in pending { m(&snap) }
        if snap.healStaleInFlight() {
            rateMeter.reset()
            rateBusyBytes = 0
            vaultRateMeters = [:]
            vaultBusyBytes = [:]
            let heal: Mutation = { s in _ = s.healStaleInFlight() }
            pending.append(heal)
            schedulePersistUnlocked(urgent: false)
        }
        memory = snap
        return snap
    }

    /// Counters for one vault (convenience over `load()`).
    public static func load(vaultID: String?) -> VaultTransferCounters {
        load().counters(forVault: vaultID)
    }

    public static func reset() {
        lock.lock()
        memory = TransferSnapshot.empty
        pending = []
        rateMeter.reset()
        rateBusyBytes = 0
        vaultRateMeters = [:]
        vaultBusyBytes = [:]
        withFileLock { saveUnlocked(TransferSnapshot.empty) }
        lock.unlock()
        DistributedNotificationCenter.default().post(name: didChangeNotification, object: nil)
    }

    /// Zero one vault's counters (Reset on a vault card). Global totals keep it.
    public static func reset(vaultID: String) {
        lock.lock()
        vaultRateMeters[vaultID] = nil
        vaultBusyBytes[vaultID] = nil
        lock.unlock()
        mutate(urgent: true) { s in
            let inFlight = s.perVault[vaultID]?.inFlight ?? 0
            var fresh = VaultTransferCounters()
            fresh.inFlight = inFlight
            fresh.updatedAt = Date()
            s.perVault[vaultID] = fresh
        }
    }

    /// Drop a removed vault's slice entirely.
    public static func forget(vaultID: String) {
        mutate(urgent: true) { s in s.perVault[vaultID] = nil }
    }

    /// Write queued mutations now (tests; app termination).
    public static func flush() {
        persistQueue.sync {}
        lock.lock()
        persistUnlocked()
        lock.unlock()
    }

    @discardableResult
    public static func beginRun() -> UUID {
        let id = UUID()
        let now = Date()
        mutate { s in
            s.latestRunID = id
            s.latestRunStartedAt = now
            s.activeRunID = id
            s.updatedAt = now
        }
        return id
    }

    public static func endRun(_ id: UUID) {
        let now = Date()
        mutate { s in
            if s.activeRunID == id { s.activeRunID = nil }
            s.updatedAt = now
        }
    }

    public static func clearFailureHistory() {
        let now = Date()
        mutate(urgent: true) { s in
            s.failedPuts = 0
            s.lastError = nil
            s.failureHistory = []
            s.latestRunID = nil
            s.latestRunStartedAt = nil
            s.updatedAt = now
            for key in s.perVault.keys {
                s.perVault[key]?.failedPuts = 0
                s.perVault[key]?.lastError = nil
            }
        }
    }

    /// Poll until no remote puts are in flight (or timeout). With a vault ID only
    /// that vault's puts count, so locking one vault does not wait on another.
    @discardableResult
    public static func waitUntilIdle(
        vaultID: String? = nil,
        timeoutSeconds: TimeInterval = 600,
        quietSeconds: TimeInterval = 0.75,
        onProgress: ((TransferSnapshot) -> Void)? = nil
    ) async -> Bool {
        func busy(_ s: TransferSnapshot) -> Int {
            vaultID.map { s.counters(forVault: $0).inFlight } ?? s.inFlight
        }
        let deadline = Date().addingTimeInterval(timeoutSeconds)
        while Date() < deadline {
            let snap = load()
            onProgress?(snap)
            if busy(snap) == 0 {
                try? await Task.sleep(nanoseconds: UInt64(quietSeconds * 1_000_000_000))
                if busy(load()) == 0 { return true }
                continue
            }
            try? await Task.sleep(nanoseconds: 400_000_000)
        }
        return busy(load()) == 0
    }

    @discardableResult
    public static func beginPut(
        name: String,
        sourceID: String? = nil,
        runID: UUID? = nil,
        operation: String = "Upload",
        vaultID: String? = nil
    ) -> UUID {
        let token = UUID()
        let now = Date()
        lock.lock()
        pendingPuts[token] = PendingPut(path: name, sourceID: sourceID, runID: runID, operation: operation, vaultID: vaultID)
        // New busy period when nothing was in flight / meter was cleared.
        if !rateMeter.hasSamples {
            rateBusyBytes = 0
            _ = rateMeter.observe(cumulativeBytes: 0)
        }
        if let vaultID, !(vaultRateMeters[vaultID]?.hasSamples ?? false) {
            var m = SlidingByteRateMeter()
            _ = m.observe(cumulativeBytes: 0)
            vaultRateMeters[vaultID] = m
            vaultBusyBytes[vaultID] = 0
        }
        lock.unlock()
        mutate { s in
            s.inFlight += 1
            s.currentName = name
            s.lastError = nil
            s.updatedAt = now
            if let vaultID {
                var v = s.perVault[vaultID] ?? VaultTransferCounters()
                v.inFlight += 1
                v.currentName = name
                v.lastError = nil
                v.updatedAt = now
                s.perVault[vaultID] = v
            }
        }
        return token
    }

    public static func endPutSuccess(token: UUID, bytes: Int64) {
        let now = Date()
        let size = max(0, bytes)
        var rate = 0.0
        var vaultRate = 0.0
        lock.lock()
        let put = pendingPuts.removeValue(forKey: token)
        rateBusyBytes += size
        if let avg = rateMeter.observe(cumulativeBytes: rateBusyBytes) { rate = avg }
        if let vaultID = put?.vaultID, var m = vaultRateMeters[vaultID] {
            let total = (vaultBusyBytes[vaultID] ?? 0) + size
            vaultBusyBytes[vaultID] = total
            if let avg = m.observe(cumulativeBytes: total) { vaultRate = avg }
            vaultRateMeters[vaultID] = m
        }
        lock.unlock()

        mutate { s in
            s.inFlight = max(0, s.inFlight - 1)
            s.completedPuts += 1
            s.bytesUploaded += size
            s.lastRemoteCommitAt = now
            s.updatedAt = now
            if s.inFlight == 0 { s.currentName = nil }
            if rate > 0 { s.uploadBytesPerSecond = rate }
            if let vaultID = put?.vaultID {
                var v = s.perVault[vaultID] ?? VaultTransferCounters()
                v.inFlight = max(0, v.inFlight - 1)
                v.completedPuts += 1
                v.bytesUploaded += size
                v.lastRemoteCommitAt = now
                v.updatedAt = now
                if v.inFlight == 0 { v.currentName = nil }
                if vaultRate > 0 { v.uploadBytesPerSecond = vaultRate }
                s.perVault[vaultID] = v
            }
            // Source IDs make Backup paths unambiguous. Finder writes currently
            // provide only a basename, so do not auto-resolve an unrelated item
            // with the same name in another directory.
            if let put, put.sourceID != nil {
                for index in s.failureHistory.indices
                where s.failureHistory[index].status == .unresolved
                    && s.failureHistory[index].path == put.path
                    && s.failureHistory[index].sourceID == put.sourceID
                {
                    s.failureHistory[index].status = .resolved
                    s.failureHistory[index].resolvedAt = now
                }
            }
        }
        resetMetersIfIdle(vaultID: put?.vaultID)
    }

    public static func endPutFailure(token: UUID, error: Error) {
        let now = Date()
        lock.lock()
        let put = pendingPuts.removeValue(forKey: token)
        lock.unlock()
        let detail = classify(error)
        mutate { s in
            s.inFlight = max(0, s.inFlight - 1)
            s.failedPuts += 1
            s.lastError = detail.message
            let context = put ?? PendingPut(
                path: s.currentName ?? "Unknown item",
                sourceID: nil,
                runID: s.activeRunID,
                operation: "Upload",
                vaultID: nil
            )
            s.failureHistory.append(TransferFailure(
                runID: context.runID,
                sourceID: context.sourceID,
                path: context.path,
                timestamp: now,
                category: detail.category,
                operation: context.operation,
                attempts: detail.attempts,
                retryable: detail.retryable,
                message: detail.message
            ))
            if s.failureHistory.count > maxFailureHistory {
                s.failureHistory.removeFirst(s.failureHistory.count - maxFailureHistory)
            }
            s.updatedAt = now
            if s.inFlight == 0 { s.currentName = nil }
            if let vaultID = put?.vaultID {
                var v = s.perVault[vaultID] ?? VaultTransferCounters()
                v.inFlight = max(0, v.inFlight - 1)
                v.failedPuts += 1
                v.lastError = detail.message
                v.updatedAt = now
                if v.inFlight == 0 { v.currentName = nil }
                s.perVault[vaultID] = v
            }
        }
        resetMetersIfIdle(vaultID: put?.vaultID)
    }

    public static func recordDeleteSuccess(vaultID: String? = nil) {
        let now = Date()
        mutate { s in
            s.completedDeletes += 1
            s.lastRemoteCommitAt = now
            s.updatedAt = now
            if let vaultID {
                var v = s.perVault[vaultID] ?? VaultTransferCounters()
                v.completedDeletes += 1
                v.lastRemoteCommitAt = now
                v.updatedAt = now
                s.perVault[vaultID] = v
            }
        }
    }

    public static func recordDownload(bytes: Int64, vaultID: String? = nil) {
        let now = Date()
        let size = max(0, bytes)
        mutate { s in
            s.bytesDownloaded += size
            s.updatedAt = now
            if let vaultID {
                var v = s.perVault[vaultID] ?? VaultTransferCounters()
                v.bytesDownloaded += size
                v.updatedAt = now
                s.perVault[vaultID] = v
            }
        }
    }

    // MARK: - Internals

    private static func resetMetersIfIdle(vaultID: String?) {
        lock.lock()
        let view = memory ?? .empty
        if view.inFlight == 0 {
            rateMeter.reset()
            rateBusyBytes = 0
        }
        if let vaultID, view.counters(forVault: vaultID).inFlight == 0 {
            vaultRateMeters[vaultID] = nil
            vaultBusyBytes[vaultID] = nil
        }
        lock.unlock()
    }

    private static func mutate(urgent: Bool = false, _ body: @escaping Mutation) {
        lock.lock()
        var view = memory ?? withFileLock { loadUnlocked() }
        let prevInFlight = view.inFlight
        body(&view)
        memory = view
        pending.append(body)
        // Persist quickly when inFlight crosses 0↔N so the live strip is not stuck
        // at idle while puts are already encrypting/uploading; otherwise batch so
        // dozens of parallel puts do not thrash the App Group JSON.
        let edge = (prevInFlight == 0) != (view.inFlight == 0)
        schedulePersistUnlocked(urgent: urgent || edge)
        lock.unlock()
    }

    /// Caller holds `lock`.
    private static func schedulePersistUnlocked(urgent: Bool) {
        if !persistPending {
            persistPending = true
            persistQueue.asyncAfter(deadline: .now() + (urgent ? 0.02 : 0.2)) {
                lock.lock()
                persistPending = false
                persistUnlocked()
                lock.unlock()
            }
        }
        if !notifyPending {
            notifyPending = true
            persistQueue.asyncAfter(deadline: .now() + (urgent ? 0.03 : 0.25)) {
                lock.lock()
                notifyPending = false
                lock.unlock()
                DistributedNotificationCenter.default().post(name: didChangeNotification, object: nil)
            }
        }
    }

    /// Caller holds `lock`. Read-merge-write under the cross-process file lock.
    private static func persistUnlocked() {
        guard !pending.isEmpty else { return }
        let ops = pending
        pending = []
        let merged: TransferSnapshot = withFileLock {
            var disk = loadUnlocked()
            for m in ops { m(&disk) }
            saveUnlocked(disk)
            return disk
        }
        memory = merged
    }

    /// Advisory `flock` shared by the app and the extension (same App Group).
    /// Falls back to running unlocked if the lock file cannot be opened.
    private static func withFileLock<T>(_ body: () -> T) -> T {
        guard let url = lockURL else { return body() }
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let fd = open(url.path, O_RDWR | O_CREAT, 0o600)
        guard fd >= 0 else { return body() }
        defer { close(fd) }
        flock(fd, LOCK_EX)
        defer { flock(fd, LOCK_UN) }
        return body()
    }

    private static func loadUnlocked() -> TransferSnapshot {
        guard let url = fileURL,
              let data = try? Data(contentsOf: url),
              let snap = try? JSONDecoder().decode(TransferSnapshot.self, from: data)
        else {
            return TransferSnapshot.empty
        }
        return snap
    }

    private static func saveUnlocked(_ snap: TransferSnapshot) {
        guard let url = fileURL else { return }
        do {
            try FileManager.default.createDirectory(
                at: url.deletingLastPathComponent(),
                withIntermediateDirectories: true
            )
            let data = try JSONEncoder().encode(snap)
            try data.write(to: url, options: .atomic)
        } catch {
            // Best-effort; never fail vault I/O because metrics could not persist.
        }
    }

    private static func classify(_ error: Error) -> (
        category: String,
        attempts: Int,
        retryable: Bool,
        message: String
    ) {
        let message = String(error.localizedDescription.prefix(240))
        let lower = message.lowercased()
        if lower.contains("access denied") || lower.contains("http 401") || lower.contains("http 403") {
            return ("Authentication", 1, false, message)
        }
        if lower.contains("timed out") || lower.contains("network")
            || lower.contains("not connected") || lower.contains("connection")
            || lower.contains("nsurlerrordomain")
        {
            return ("Network", 5, true, message)
        }
        if lower.contains("encrypt") || lower.contains("cipher") || lower.contains("vault") {
            return ("Vault", 0, false, message)
        }
        if lower.contains("file") || lower.contains("volume") || lower.contains("permission") {
            return ("Local source", 0, true, message)
        }
        return ("Other", 1, true, message)
    }
}
