import Foundation

/// Rough strength hint for a new vault password. Not a guarantee: it nudges
/// toward long passphrases (length matters most for scrypt-protected keys).
public enum PasswordStrength: Int, Comparable, Sendable {
    case tooShort, weak, fair, strong

    public static func < (a: Self, b: Self) -> Bool { a.rawValue < b.rawValue }

    public static func evaluate(_ password: String) -> PasswordStrength {
        let n = password.count
        if n < 8 { return .tooShort }
        var classes = 0
        if password.rangeOfCharacter(from: .lowercaseLetters) != nil { classes += 1 }
        if password.rangeOfCharacter(from: .uppercaseLetters) != nil { classes += 1 }
        if password.rangeOfCharacter(from: .decimalDigits) != nil { classes += 1 }
        if password.rangeOfCharacter(from: CharacterSet.alphanumerics.inverted) != nil { classes += 1 }
        let unique = Set(password).count
        if unique <= 3 { return .weak }
        if n >= 20 || (n >= 14 && classes >= 3) { return .strong }
        if n >= 12 || (n >= 10 && classes >= 3) { return .fair }
        return .weak
    }

    public var label: String {
        switch self {
        case .tooShort: return "Too short (at least 8 characters)"
        case .weak: return "Weak: use a longer passphrase"
        case .fair: return "Fair: longer is better"
        case .strong: return "Strong"
        }
    }
}
