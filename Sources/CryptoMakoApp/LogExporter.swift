import AppKit
import CryptoMakoShared
import UniformTypeIdentifiers

/// Settings > Logging > Export Logs…: saves CryptoMako's unified log entries from the
/// last 24 hours (`/usr/bin/log show`, subsystem `net.gschimmel.cryptomako`) to a file
/// the user picks. Values logged as private stay redacted (`<private>` or a hash).
enum LogExporter {
    static let hours = 24

    @MainActor
    static func exportWithSavePanel() async -> String {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "CryptoMako-logs-\(stamp()).txt"
        panel.allowedContentTypes = [.plainText]
        panel.canCreateDirectories = true
        guard panel.runModal() == .OK, let url = panel.url else { return "" }
        let args = LogExport.arguments(lastHours: hours, level: .debug)
        do {
            try await Task.detached(priority: .userInitiated) { try run(args: args, to: url) }.value
            return "Exported the last \(hours) hours of CryptoMako logs to \(url.lastPathComponent)."
        } catch {
            return "Log export failed: \(error.localizedDescription)"
        }
    }

    private static func stamp() -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyyMMdd-HHmmss"
        return f.string(from: Date())
    }

    nonisolated static func run(args: [String], to url: URL) throws {
        try? FileManager.default.removeItem(at: url)
        guard FileManager.default.createFile(atPath: url.path, contents: nil, attributes: [.posixPermissions: 0o600]) else {
            throw CocoaError(.fileWriteNoPermission)
        }
        let handle = try FileHandle(forWritingTo: url)
        defer { try? handle.close() }
        let process = Process()
        process.executableURL = URL(fileURLWithPath: LogExport.tool)
        process.arguments = args
        process.standardOutput = handle
        process.standardError = handle
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else {
            throw CocoaError(.fileWriteUnknown)
        }
    }
}
