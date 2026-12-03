import Foundation

/// Cleartext temp files behind the FUSE sync volume:
/// `FileManager.default.temporaryDirectory/fuse-<UUID>`.
///
/// They hold decrypted content while a file is open on the volume and are
/// normally removed on release. A crash or a Lock with files still open can
/// leave them behind, so the app sweeps them on launch and on Lock, and creates
/// them owner-only (0600).
public enum FuseTempFiles: Sendable {
    public static let fileNamePrefix = "fuse-"
    public static let permissions: Int = 0o600

    private static let uuidPattern =
        #"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"#

    /// Pure: whether `name` is exactly the FUSE temp naming pattern.
    public static func matchesPattern(_ name: String) -> Bool {
        guard name.hasPrefix(fileNamePrefix) else { return false }
        let uuidPart = String(name.dropFirst(fileNamePrefix.count))
        return uuidPart.range(of: uuidPattern, options: .regularExpression) != nil
    }

    /// A fresh temp URL (not yet created).
    public static func newURL(in directory: URL = FileManager.default.temporaryDirectory) -> URL {
        directory.appendingPathComponent(fileNamePrefix + UUID().uuidString)
    }

    /// Creates an empty owner-only file at `url`.
    @discardableResult
    public static func createEmpty(at url: URL) -> Bool {
        FileManager.default.createFile(
            atPath: url.path,
            contents: Data(),
            attributes: [.posixPermissions: NSNumber(value: permissions)]
        )
    }

    /// Re-applies 0600 (a writer may have replaced the file).
    public static func restrict(_ url: URL) {
        try? FileManager.default.setAttributes(
            [.posixPermissions: NSNumber(value: permissions)],
            ofItemAtPath: url.path
        )
    }

    /// Deletes every `fuse-<UUID>` regular file directly in `directory`.
    /// Returns how many were removed. Never follows into subdirectories.
    @discardableResult
    public static func sweep(in directory: URL = FileManager.default.temporaryDirectory) -> Int {
        let fm = FileManager.default
        guard let names = try? fm.contentsOfDirectory(atPath: directory.path) else { return 0 }
        var removed = 0
        for name in names where matchesPattern(name) {
            let url = directory.appendingPathComponent(name)
            let values = try? url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey])
            guard values?.isSymbolicLink != true, values?.isRegularFile == true else { continue }
            if (try? fm.removeItem(at: url)) != nil { removed += 1 }
        }
        return removed
    }
}
