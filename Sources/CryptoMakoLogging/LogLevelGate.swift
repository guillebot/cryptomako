import Foundation

/// Current `logLevel`, read from the app-group `app-preferences.json` that the app,
/// the File Provider extension and the Sync (FUSE) volume share.
///
/// The level is re-checked at most every `refreshInterval` seconds (only the file's
/// modification date unless it changed), so a change in Settings reaches a running
/// extension within a couple of seconds without a restart. A missing or unreadable
/// file means the default level (`warning`).
public final class LogLevelGate: @unchecked Sendable {
    /// Must match `AppIdentifiers.appGroup` (CryptoMakoShared; a test checks).
    public static let appGroup = "H4K6YW7MQM.group.net.gschimmel.cryptomako"
    public static let preferencesFileName = "app-preferences.json"

    public static var defaultFileURL: URL? {
        FileManager.default
            .containerURL(forSecurityApplicationGroupIdentifier: appGroup)?
            .appendingPathComponent(preferencesFileName)
    }

    public static let shared = LogLevelGate(fileURL: defaultFileURL)

    private let lock = NSLock()
    private let fileURL: URL?
    private let refreshInterval: TimeInterval
    private let now: @Sendable () -> Date
    private var cached: LogLevel = .defaultLevel
    private var lastCheck: Date = .distantPast
    private var lastStamp: FileStamp?

    private struct FileStamp: Equatable {
        let modified: Date?
        let size: Int?
    }

    private struct LevelOnly: Decodable {
        let logLevel: LogLevel?
    }

    public init(
        fileURL: URL?,
        refreshInterval: TimeInterval = 2,
        now: @escaping @Sendable () -> Date = { Date() }
    ) {
        self.fileURL = fileURL
        self.refreshInterval = refreshInterval
        self.now = now
    }

    /// The level in force now.
    public var level: LogLevel {
        lock.lock()
        defer { lock.unlock() }
        let t = now()
        if t.timeIntervalSince(lastCheck) >= refreshInterval || t < lastCheck {
            lastCheck = t
            reloadLocked()
        }
        return cached
    }

    public func allows(_ message: LogLevel) -> Bool {
        level.allows(message)
    }

    /// Re-read the file on the next check (Settings calls this right after saving).
    public func invalidate() {
        lock.lock()
        lastCheck = .distantPast
        lastStamp = nil
        lock.unlock()
    }

    private func reloadLocked() {
        guard let url = fileURL else {
            cached = .defaultLevel
            return
        }
        let attrs = try? FileManager.default.attributesOfItem(atPath: url.path)
        guard let attrs else {
            cached = .defaultLevel
            lastStamp = nil
            return
        }
        let stamp = FileStamp(
            modified: attrs[.modificationDate] as? Date,
            size: (attrs[.size] as? NSNumber)?.intValue
        )
        if stamp == lastStamp { return }
        lastStamp = stamp
        guard let data = try? Data(contentsOf: url),
              let decoded = try? JSONDecoder().decode(LevelOnly.self, from: data)
        else {
            cached = .defaultLevel
            return
        }
        cached = decoded.logLevel ?? .defaultLevel
    }
}
