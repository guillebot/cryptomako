import CryptoMakoLogging
import Foundation
#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

// MARK: - Enums

public enum BackupStatusPlatform: String, Codable, Sendable, Equatable {
    case macos
    case windows
    case linux
    case ios
    case android
}

public enum BackupStatusStorageMode: String, Codable, Sendable, Equatable {
    case s3
    case local
}

public enum BackupStatusSourceKind: String, Codable, Sendable, Equatable {
    case local
    case smb
}

public enum BackupStatusTransferMode: String, Codable, Sendable, Equatable {
    case backup
    case sync
}

public enum BackupStatusEngine: String, Codable, Sendable, Equatable {
    case native
    case rclone
}

public enum BackupStatusRunOutcome: String, Codable, Sendable, Equatable {
    case succeeded
    case failed
    case cancelled
}

// MARK: - Redaction & sanitization helpers

public enum BackupStatusRedaction {
    /// Scrub secrets, tokens, URL credentials, quoted filenames, and paths from an error string.
    public static func redactError(_ text: String?) -> String? {
        guard let text else { return nil }
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        return LogRedaction.scrub(trimmed)
    }

    /// Scrub a Swift/NSError into a concise public summary safe for status.json / runs.jsonl.
    public static func redact(error: Error) -> String {
        LogRedaction.describe(error)
    }

    /// Remove any accidental userinfo/query/fragment from an S3 endpoint URL before recording it.
    public static func sanitizeEndpoint(_ endpoint: String?) -> String? {
        guard let endpoint else { return nil }
        let trimmed = endpoint.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        guard var comps = URLComponents(string: trimmed) else {
            return LogRedaction.scrub(trimmed)
        }
        comps.user = nil
        comps.password = nil
        comps.query = nil
        comps.fragment = nil
        return comps.string ?? trimmed
    }

    /// Parse (server, share) from an smb://host[:port]/share[/...] URL without credentials.
    public static func parseSMBHostAndShare(from smbURL: String?) -> (server: String?, share: String?) {
        guard let smbURL, !smbURL.isEmpty, let url = URL(string: smbURL) else {
            return (nil, nil)
        }
        let host = url.host?.isEmpty == false ? url.host : nil
        let share = url.path.split(separator: "/").map(String.init).first
        return (host, share)
    }
}

// MARK: - Models (schemaVersion: 1)

public struct BackupStatusVault: Codable, Sendable, Equatable {
    public var id: String
    public var name: String
    public var storageMode: BackupStatusStorageMode
    public var endpoint: String?
    public var bucket: String?
    public var prefix: String?
    public var localPath: String?
    public var unlocked: Bool
    public var mounted: Bool
    public var mountPath: String?
    public var status: String

    public init(
        id: String,
        name: String,
        storageMode: BackupStatusStorageMode,
        endpoint: String? = nil,
        bucket: String? = nil,
        prefix: String? = nil,
        localPath: String? = nil,
        unlocked: Bool,
        mounted: Bool,
        mountPath: String? = nil,
        status: String
    ) {
        self.id = id
        self.name = name
        self.storageMode = storageMode
        self.endpoint = BackupStatusRedaction.sanitizeEndpoint(endpoint)
        self.bucket = bucket?.isEmpty == false ? bucket : nil
        self.prefix = prefix?.isEmpty == false ? prefix : nil
        self.localPath = localPath?.isEmpty == false ? localPath : nil
        self.unlocked = unlocked
        self.mounted = mounted
        self.mountPath = mountPath?.isEmpty == false ? mountPath : nil
        self.status = status
    }
}

public struct BackupStatusLastRun: Codable, Sendable, Equatable {
    public var runId: String
    public var engine: BackupStatusEngine
    public var startedAt: Date
    public var finishedAt: Date
    public var durationSeconds: Double
    public var status: BackupStatusRunOutcome
    public var filesUploaded: Int
    public var filesDeleted: Int
    public var bytesUploaded: Int64
    public var error: String?

    public init(
        runId: String,
        engine: BackupStatusEngine,
        startedAt: Date,
        finishedAt: Date,
        durationSeconds: Double? = nil,
        status: BackupStatusRunOutcome,
        filesUploaded: Int,
        filesDeleted: Int,
        bytesUploaded: Int64,
        error: String? = nil
    ) {
        self.runId = runId
        self.engine = engine
        self.startedAt = startedAt
        self.finishedAt = finishedAt
        self.durationSeconds = durationSeconds ?? max(0, finishedAt.timeIntervalSince(startedAt))
        self.status = status
        self.filesUploaded = filesUploaded
        self.filesDeleted = filesDeleted
        self.bytesUploaded = bytesUploaded
        self.error = BackupStatusRedaction.redactError(error)
    }
}

public struct BackupStatusSource: Codable, Sendable, Equatable {
    public var id: String
    public var label: String
    public var kind: BackupStatusSourceKind
    public var sourcePath: String
    public var smbServer: String?
    public var smbShare: String?
    public var destinationVaultId: String?
    public var destinationVaultName: String?
    public var destinationFolder: String
    public var mode: BackupStatusTransferMode
    public var lastFullSyncAt: Date?
    public var lastRun: BackupStatusLastRun?

    public init(
        id: String,
        label: String,
        kind: BackupStatusSourceKind,
        sourcePath: String,
        smbServer: String? = nil,
        smbShare: String? = nil,
        destinationVaultId: String? = nil,
        destinationVaultName: String? = nil,
        destinationFolder: String,
        mode: BackupStatusTransferMode,
        lastFullSyncAt: Date? = nil,
        lastRun: BackupStatusLastRun? = nil
    ) {
        self.id = id
        self.label = label
        self.kind = kind
        self.sourcePath = sourcePath
        self.smbServer = smbServer?.isEmpty == false ? smbServer : nil
        self.smbShare = smbShare?.isEmpty == false ? smbShare : nil
        self.destinationVaultId = destinationVaultId?.isEmpty == false ? destinationVaultId : nil
        self.destinationVaultName = destinationVaultName?.isEmpty == false ? destinationVaultName : nil
        self.destinationFolder = destinationFolder
        self.mode = mode
        self.lastFullSyncAt = lastFullSyncAt
        self.lastRun = lastRun
    }
}

public struct BackupStatusActiveRun: Codable, Sendable, Equatable {
    public var runId: String
    public var startedAt: Date
    public var engine: BackupStatusEngine
    public var vaultId: String
    public var vaultName: String
    public var sourceIds: [String]
    public var mode: BackupStatusTransferMode
    public var phase: String
    public var filesUploaded: Int
    public var filesDeleted: Int
    public var bytesUploaded: Int64
    public var totalFiles: Int?
    public var totalBytes: Int64?

    public init(
        runId: String,
        startedAt: Date,
        engine: BackupStatusEngine,
        vaultId: String,
        vaultName: String,
        sourceIds: [String],
        mode: BackupStatusTransferMode,
        phase: String,
        filesUploaded: Int = 0,
        filesDeleted: Int = 0,
        bytesUploaded: Int64 = 0,
        totalFiles: Int? = nil,
        totalBytes: Int64? = nil
    ) {
        self.runId = runId
        self.startedAt = startedAt
        self.engine = engine
        self.vaultId = vaultId
        self.vaultName = vaultName
        self.sourceIds = sourceIds
        self.mode = mode
        self.phase = phase
        self.filesUploaded = filesUploaded
        self.filesDeleted = filesDeleted
        self.bytesUploaded = bytesUploaded
        self.totalFiles = totalFiles
        self.totalBytes = totalBytes
    }
}

public struct BackupStatusSnapshot: Codable, Sendable, Equatable {
    public static let currentSchemaVersion = 1

    public var schemaVersion: Int
    public var updatedAt: Date
    public var host: String
    public var platform: BackupStatusPlatform
    public var appVersion: String
    public var vaults: [BackupStatusVault]
    public var sources: [BackupStatusSource]
    public var activeRun: BackupStatusActiveRun?

    public init(
        schemaVersion: Int = BackupStatusSnapshot.currentSchemaVersion,
        updatedAt: Date = Date(),
        host: String,
        platform: BackupStatusPlatform,
        appVersion: String,
        vaults: [BackupStatusVault],
        sources: [BackupStatusSource],
        activeRun: BackupStatusActiveRun? = nil
    ) {
        self.schemaVersion = schemaVersion
        self.updatedAt = updatedAt
        self.host = host
        self.platform = platform
        self.appVersion = appVersion
        self.vaults = vaults
        self.sources = sources
        self.activeRun = activeRun
    }
}

public struct BackupRunSourceSummary: Codable, Sendable, Equatable {
    public var id: String
    public var label: String
    public var kind: BackupStatusSourceKind
    public var sourcePath: String
    public var destinationFolder: String
    public var mode: BackupStatusTransferMode

    public init(
        id: String,
        label: String,
        kind: BackupStatusSourceKind,
        sourcePath: String,
        destinationFolder: String,
        mode: BackupStatusTransferMode
    ) {
        self.id = id
        self.label = label
        self.kind = kind
        self.sourcePath = sourcePath
        self.destinationFolder = destinationFolder
        self.mode = mode
    }
}

public struct BackupRunRecord: Codable, Sendable, Equatable {
    public static let currentSchemaVersion = 1

    public var schemaVersion: Int
    public var runId: String
    public var host: String
    public var platform: BackupStatusPlatform
    public var appVersion: String
    public var engine: BackupStatusEngine
    public var startedAt: Date
    public var finishedAt: Date
    public var durationSeconds: Double
    public var status: BackupStatusRunOutcome
    public var vaultId: String
    public var vaultName: String
    public var destinationEndpoint: String?
    public var destinationBucket: String?
    public var destinationPrefix: String?
    public var sources: [BackupRunSourceSummary]
    public var filesUploaded: Int
    public var filesDeleted: Int
    public var bytesUploaded: Int64
    public var error: String?

    public init(
        schemaVersion: Int = BackupRunRecord.currentSchemaVersion,
        runId: String,
        host: String,
        platform: BackupStatusPlatform,
        appVersion: String,
        engine: BackupStatusEngine,
        startedAt: Date,
        finishedAt: Date,
        durationSeconds: Double? = nil,
        status: BackupStatusRunOutcome,
        vaultId: String,
        vaultName: String,
        destinationEndpoint: String? = nil,
        destinationBucket: String? = nil,
        destinationPrefix: String? = nil,
        sources: [BackupRunSourceSummary],
        filesUploaded: Int,
        filesDeleted: Int,
        bytesUploaded: Int64,
        error: String? = nil
    ) {
        self.schemaVersion = schemaVersion
        self.runId = runId
        self.host = host
        self.platform = platform
        self.appVersion = appVersion
        self.engine = engine
        self.startedAt = startedAt
        self.finishedAt = finishedAt
        self.durationSeconds = durationSeconds ?? max(0, finishedAt.timeIntervalSince(startedAt))
        self.status = status
        self.vaultId = vaultId
        self.vaultName = vaultName
        self.destinationEndpoint = BackupStatusRedaction.sanitizeEndpoint(destinationEndpoint)
        self.destinationBucket = destinationBucket?.isEmpty == false ? destinationBucket : nil
        self.destinationPrefix = destinationPrefix?.isEmpty == false ? destinationPrefix : nil
        self.sources = sources
        self.filesUploaded = filesUploaded
        self.filesDeleted = filesDeleted
        self.bytesUploaded = bytesUploaded
        self.error = BackupStatusRedaction.redactError(error)
    }

    public var asLastRun: BackupStatusLastRun {
        BackupStatusLastRun(
            runId: runId,
            engine: engine,
            startedAt: startedAt,
            finishedAt: finishedAt,
            durationSeconds: durationSeconds,
            status: status,
            filesUploaded: filesUploaded,
            filesDeleted: filesDeleted,
            bytesUploaded: bytesUploaded,
            error: error
        )
    }
}

// MARK: - Writer

/// Writes status.json (atomically, mode 0600) and appends runs.jsonl (mode 0600,
/// bounded rotation) in a user-readable, non-TCC directory.
public final class BackupStatusWriter: @unchecked Sendable {
    public static let defaultMaxRunsBeforeRotate = 1200
    public static let defaultKeepRunsOnRotate = 1000

    public let directory: URL
    public let maxRunsBeforeRotate: Int
    public let keepRunsOnRotate: Int

    private let lock = NSLock()
    private static let log = CMLog(category: "backup-status")

    public static var defaultDirectory: URL {
        #if os(macOS)
        return FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library", isDirectory: true)
            .appendingPathComponent("Application Support", isDirectory: true)
            .appendingPathComponent("CryptoMako", isDirectory: true)
        #elseif os(Linux)
        if let xdg = ProcessInfo.processInfo.environment["XDG_STATE_HOME"], !xdg.isEmpty {
            return URL(fileURLWithPath: xdg, isDirectory: true)
                .appendingPathComponent("cryptomako", isDirectory: true)
        }
        return FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent(".local", isDirectory: true)
            .appendingPathComponent("state", isDirectory: true)
            .appendingPathComponent("cryptomako", isDirectory: true)
        #else
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        return base.appendingPathComponent("CryptoMako", isDirectory: true)
        #endif
    }

    public init(
        directory: URL = BackupStatusWriter.defaultDirectory,
        maxRunsBeforeRotate: Int = BackupStatusWriter.defaultMaxRunsBeforeRotate,
        keepRunsOnRotate: Int = BackupStatusWriter.defaultKeepRunsOnRotate
    ) {
        self.directory = directory
        self.maxRunsBeforeRotate = max(1, maxRunsBeforeRotate)
        self.keepRunsOnRotate = max(1, min(keepRunsOnRotate, self.maxRunsBeforeRotate))
    }

    public var statusFileURL: URL {
        directory.appendingPathComponent("status.json", isDirectory: false)
    }

    public var runsFileURL: URL {
        directory.appendingPathComponent("runs.jsonl", isDirectory: false)
    }

    public static func makeStatusEncoder() -> JSONEncoder {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        return encoder
    }

    public static func makeRunLineEncoder() -> JSONEncoder {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        return encoder
    }

    public static func makeDecoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return decoder
    }

    public func writeStatus(_ snapshot: BackupStatusSnapshot) throws {
        lock.lock()
        defer { lock.unlock() }

        try ensureDirectory()
        var data = try Self.makeStatusEncoder().encode(snapshot)
        data.append(0x0A)
        try writeAtomic(data: data, to: statusFileURL, permissions: 0o600)
    }

    public func writeStatusBestEffort(_ snapshot: BackupStatusSnapshot) {
        do {
            try writeStatus(snapshot)
        } catch {
            Self.log.warning?.warning("failed to write status.json: \(LogRedaction.describe(error), privacy: .public)")
        }
    }

    public func appendRun(_ record: BackupRunRecord) throws {
        lock.lock()
        defer { lock.unlock() }

        try ensureDirectory()
        var line = try Self.makeRunLineEncoder().encode(record)
        line.append(0x0A)
        try appendBytes(line, to: runsFileURL, permissions: 0o600)
        try rotateRunsIfNeeded()
    }

    public func appendRunBestEffort(_ record: BackupRunRecord) {
        do {
            try appendRun(record)
        } catch {
            Self.log.warning?.warning("failed to append runs.jsonl: \(LogRedaction.describe(error), privacy: .public)")
        }
    }

    /// Best-effort read of runs.jsonl to restore each source's most recent lastRun across app restarts.
    public func loadLastRunsBySource() -> [String: BackupStatusLastRun] {
        lock.lock()
        defer { lock.unlock() }

        guard let data = try? Data(contentsOf: runsFileURL),
              let content = String(data: data, encoding: .utf8)
        else {
            return [:]
        }
        let decoder = Self.makeDecoder()
        var result: [String: BackupStatusLastRun] = [:]
        for rawLine in content.split(separator: "\n", omittingEmptySubsequences: true) {
            guard let lineData = rawLine.data(using: .utf8),
                  let record = try? decoder.decode(BackupRunRecord.self, from: lineData)
            else {
                continue
            }
            let lastRun = record.asLastRun
            for source in record.sources {
                if let existing = result[source.id], existing.finishedAt > lastRun.finishedAt {
                    continue
                }
                result[source.id] = lastRun
            }
        }
        return result
    }

    // MARK: - Private file helpers

    private func ensureDirectory() throws {
        try FileManager.default.createDirectory(
            at: directory,
            withIntermediateDirectories: true,
            attributes: [.posixPermissions: NSNumber(value: 0o700)]
        )
        _ = chmod(directory.path, mode_t(0o700))
    }

    private func writeAtomic(data: Data, to destination: URL, permissions: mode_t) throws {
        let tmpName = ".\(destination.lastPathComponent).\(UUID().uuidString).tmp"
        let tmpURL = destination.deletingLastPathComponent().appendingPathComponent(tmpName, isDirectory: false)

        let fd = open(tmpURL.path, O_WRONLY | O_CREAT | O_EXCL, permissions)
        guard fd >= 0 else {
            throw posixError("open temp status file")
        }
        var closed = false
        defer {
            if !closed { close(fd) }
        }
        do {
            _ = fchmod(fd, permissions)
            try writeAll(data, to: fd)
            if close(fd) != 0 {
                closed = true
                throw posixError("close temp status file")
            }
            closed = true
            if rename(tmpURL.path, destination.path) != 0 {
                throw posixError("rename status file")
            }
        } catch {
            _ = unlink(tmpURL.path)
            throw error
        }
    }

    private func appendBytes(_ data: Data, to destination: URL, permissions: mode_t) throws {
        let fd = open(destination.path, O_WRONLY | O_CREAT | O_APPEND, permissions)
        guard fd >= 0 else {
            throw posixError("open runs.jsonl")
        }
        defer { close(fd) }
        _ = fchmod(fd, permissions)
        try writeAll(data, to: fd)
    }

    private func writeAll(_ data: Data, to fd: Int32) throws {
        try data.withUnsafeBytes { rawBuffer in
            guard let base = rawBuffer.baseAddress else { return }
            var offset = 0
            while offset < rawBuffer.count {
                let written = write(fd, base.advanced(by: offset), rawBuffer.count - offset)
                if written < 0 {
                    if errno == EINTR { continue }
                    throw posixError("write")
                }
                offset += written
            }
        }
    }

    private func rotateRunsIfNeeded() throws {
        guard let data = try? Data(contentsOf: runsFileURL) else { return }
        let newlineCount = data.reduce(0) { $1 == 0x0A ? $0 + 1 : $0 }
        guard newlineCount > maxRunsBeforeRotate else { return }
        guard let content = String(data: data, encoding: .utf8) else { return }
        let lines = content.split(separator: "\n", omittingEmptySubsequences: true)
        guard lines.count > maxRunsBeforeRotate else { return }
        let kept = lines.suffix(keepRunsOnRotate)
        var rotated = kept.joined(separator: "\n")
        rotated.append("\n")
        guard let rotatedData = rotated.data(using: .utf8) else { return }
        try writeAtomic(data: rotatedData, to: runsFileURL, permissions: 0o600)
    }

    private func posixError(_ op: String) -> NSError {
        NSError(
            domain: NSPOSIXErrorDomain,
            code: Int(errno),
            userInfo: [NSLocalizedDescriptionKey: "\(op) failed (errno=\(errno))"]
        )
    }
}
