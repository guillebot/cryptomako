import Foundation

/// Error text that is safe to log with `privacy: .public`.
///
/// Error descriptions can carry cleartext file names (Cocoa quotes them), paths, URLs
/// with credentials or presigned queries, and tokens. `describe` keeps the error type,
/// domain and code and the wording, and replaces those parts with placeholders.
public enum LogRedaction {
    public static func describe(_ error: Error) -> String {
        let ns = error as NSError
        let kind = String(describing: type(of: error))
        var text = "\(kind) [\(ns.domain) \(ns.code)] \(scrub(message(of: error)))"
        // Underlying errors (a few levels), each scrubbed on its own message.
        var next = ns.userInfo[NSUnderlyingErrorKey] as? NSError
        var depth = 0
        while let underlying = next, depth < 3 {
            text += "; underlying [\(underlying.domain) \(underlying.code)] \(scrub(message(of: underlying)))"
            next = underlying.userInfo[NSUnderlyingErrorKey] as? NSError
            depth += 1
        }
        return cap(text, at: 400)
    }

    /// The error's own message, never `String(describing:)` of an NSError: that wraps
    /// the description in ASCII quotes, which pair up wrongly with quotes around a file
    /// name inside it and let the name through the quote rule.
    static func message(of error: Error) -> String {
        let ns = error as NSError
        if let description = ns.userInfo[NSLocalizedDescriptionKey] as? String {
            return description
        }
        if let localized = error as? LocalizedError, let description = localized.errorDescription {
            return description
        }
        if type(of: error) is NSError.Type {
            return ns.localizedDescription
        }
        // A plain Swift error: its case and payload (quoted strings are replaced whole).
        return String(describing: error)
    }

    private static func cap(_ s: String, at limit: Int) -> String {
        s.count > limit ? String(s.prefix(limit)) + "…" : s
    }

    /// Replace quoted names, paths, URLs, JWTs, AWS access key IDs and long opaque
    /// tokens in `text`. The result is capped at 300 characters.
    public static func scrub(_ text: String) -> String {
        var s = text
        // JWTs first (they contain dots that the token rule would split).
        s = replace(#"eyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*"#, in: s, with: "<jwt>")
        // URLs: keep scheme and host, drop user info, path and query.
        s = replace(#"([a-zA-Z][a-zA-Z0-9+.-]*)://(?:[^/\s@"']*@)?([^/\s"'?#:]+)(?::\d+)?[^\s"']*"#, in: s, with: "$1://$2/<redacted>")
        // Quoted names: “name”, "name", 'name'.
        s = replace(#"“[^”]*”"#, in: s, with: "“<name>”")
        s = replace(#""[^"]*""#, in: s, with: "\"<name>\"")
        s = replace(#"(?<![A-Za-z])'[^'\n]+'"#, in: s, with: "'<name>'")
        // Absolute and home paths.
        s = replace(#"(?<![A-Za-z0-9<:/])(?:~|/)(?:[^\s/:,;)\]]+/)*[^\s/:,;)\]]*"#, in: s, with: "<path>")
        // AWS access key IDs.
        s = replace(#"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b"#, in: s, with: "<key>")
        // Long opaque tokens (base64 / hex / base32, 24+ chars).
        s = replace(#"[A-Za-z0-9+/=_-]{24,}"#, in: s, with: "<redacted>")
        if s.count > 300 { s = String(s.prefix(300)) + "…" }
        return s
    }

    private static func replace(_ pattern: String, in text: String, with template: String) -> String {
        guard let re = try? NSRegularExpression(pattern: pattern) else { return text }
        let range = NSRange(text.startIndex..., in: text)
        return re.stringByReplacingMatches(in: text, range: range, withTemplate: template)
    }
}

/// Arguments for `/usr/bin/log show` that export CryptoMako's unified log entries.
/// Values logged as private stay redacted in the export.
public enum LogExport {
    public static let tool = "/usr/bin/log"

    public static func arguments(lastHours: Int, level: LogLevel) -> [String] {
        var args = ["show", "--style", "compact", "--last", "\(max(1, min(lastHours, 24 * 7)))h"]
        if level.allows(.info) { args.append("--info") }
        if level.allows(.debug) { args.append("--debug") }
        args += ["--predicate", "subsystem == \"\(CMLog.subsystem)\""]
        return args
    }
}
