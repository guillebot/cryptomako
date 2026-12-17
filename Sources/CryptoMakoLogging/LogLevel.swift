import Foundation

/// Log verbosity shared by every CryptoMako platform (prefs key `logLevel`).
///
/// Contract (docs/logging.md): `off` writes nothing, otherwise a message is written
/// when its level is at or above the chosen one (`error` is the most severe). The
/// default is `warning`. An unknown or missing value reads as the default.
public enum LogLevel: String, Codable, Sendable, CaseIterable, Hashable {
    case off
    case error
    case warning
    case info
    case debug

    public static let defaultLevel: LogLevel = .warning

    /// 0 for off, then 1 (error) to 4 (debug). Higher is more verbose.
    public var verbosity: Int {
        switch self {
        case .off: 0
        case .error: 1
        case .warning: 2
        case .info: 3
        case .debug: 4
        }
    }

    /// True when a message at `message` level is written while this level is chosen.
    public func allows(_ message: LogLevel) -> Bool {
        message != .off && self != .off && message.verbosity <= verbosity
    }

    /// Levels a user can pick when logging is on.
    public static let selectable: [LogLevel] = [.error, .warning, .info, .debug]

    public var title: String {
        switch self {
        case .off: "Off"
        case .error: "Errors"
        case .warning: "Warnings"
        case .info: "Info"
        case .debug: "Debug"
        }
    }

    /// Lenient parse: case-insensitive, accepts `warn`; nil for anything else.
    public init?(prefsValue: String) {
        let v = prefsValue.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if v == "warn" { self = .warning; return }
        guard let level = LogLevel(rawValue: v) else { return nil }
        self = level
    }

    public init(from decoder: Decoder) throws {
        let raw = try decoder.singleValueContainer().decode(String.self)
        self = LogLevel(prefsValue: raw) ?? .defaultLevel
    }
}
