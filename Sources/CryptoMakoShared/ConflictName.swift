import Foundation

/// Name for the copy of a file that lost a two-device conflict, the same on every
/// platform: "name (Conflict from <device> YYYY-MM-DD HHmm).ext", local time.
public enum ConflictName {
    public static func make(
        _ original: String,
        device: String,
        date: Date = Date(),
        timeZone: TimeZone = .current,
        counter: Int = 1
    ) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.calendar = Calendar(identifier: .gregorian)
        formatter.timeZone = timeZone
        formatter.dateFormat = "yyyy-MM-dd HHmm"
        var tag = "Conflict from \(cleanDevice(device)) \(formatter.string(from: date))"
        if counter > 1 { tag += " \(counter)" }
        let (base, ext) = split(original)
        return "\(base) (\(tag))\(ext)"
    }

    /// "name 2.ext", "name 3.ext"… for a free name in a folder.
    public static func numbered(_ original: String, _ n: Int) -> String {
        let (base, ext) = split(original)
        return "\(base) \(n)\(ext)"
    }

    /// Device display name with "/" and ":" removed (they can't appear in names everywhere).
    public static func cleanDevice(_ device: String) -> String {
        let cleaned = device.replacingOccurrences(of: "/", with: "")
            .replacingOccurrences(of: ":", with: "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return cleaned.isEmpty ? "unknown device" : cleaned
    }

    /// Splits "report.final.pdf" into ("report.final", ".pdf"); ".bashrc" and "README" have no extension.
    static func split(_ name: String) -> (String, String) {
        guard let dot = name.lastIndex(of: "."), dot != name.startIndex else { return (name, "") }
        let ext = String(name[dot...])
        if ext.count == 1 { return (name, "") }
        return (String(name[..<dot]), ext)
    }
}

/// This Mac's display name (System Settings > General > Sharing > Computer Name).
public enum DeviceName {
    public static var current: String {
        if let name = Host.current().localizedName, !name.isEmpty { return name }
        let host = ProcessInfo.processInfo.hostName
        return host.components(separatedBy: ".").first ?? host
    }
}
