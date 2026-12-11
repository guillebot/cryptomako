import Foundation

/// Cleartext name rules shared with the Windows, Linux, and iOS clients.
///
/// A decrypted name is only authentic, not safe: anyone holding the vault key can
/// encrypt `..`, a slash, or control characters. Names that break these rules are
/// never listed and never written (fail closed).
public enum VaultName {
    public enum Problem: Equatable, Sendable {
        case empty
        case dotOrDotDot
        case containsSlash
        case containsControlCharacter

        public var message: String {
            switch self {
            case .empty: return "name is empty"
            case .dotOrDotDot: return "name is \".\" or \"..\""
            case .containsSlash: return "name contains \"/\""
            case .containsControlCharacter: return "name contains NUL or a control character"
            }
        }
    }

    /// Why `name` is not allowed, or nil when it is fine.
    public static func problem(_ name: String) -> Problem? {
        if name.isEmpty { return .empty }
        if name == "." || name == ".." { return .dotOrDotDot }
        for scalar in name.unicodeScalars {
            if scalar == "/" { return .containsSlash }
            // C0 (incl. NUL), DEL, C1.
            if scalar.value < 0x20 || (0x7F...0x9F).contains(scalar.value) {
                return .containsControlCharacter
            }
        }
        return nil
    }

    public static func isValid(_ name: String) -> Bool { problem(name) == nil }

    /// Throws `VaultError.invalidName` when `name` breaks the rules.
    public static func validate(_ name: String) throws {
        if let problem = problem(name) {
            throw VaultError.invalidName(name: name, reason: problem.message)
        }
    }
}
