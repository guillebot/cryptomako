import Foundation

/// What Unlock still needs before it can run, so the Unlock popover can ask for all of it.
///
/// 1.2.16 regression fix: the 1.2.15 Keychain bug deleted both the vault password and
/// the S3 secret access key. The Unlock popover only asked for the password, so
/// `unlockFromMenu()` stopped at "Secret key is required for S3" and the popover just
/// closed. Edit Connection was offered only when the connection was incomplete, which it
/// wasn't, so Unlock looked like it did nothing.
public struct UnlockPrerequisites: Equatable, Sendable {
    public let needsPassword: Bool
    public let needsSecretKey: Bool
    public let needsConnectionEdit: Bool

    public init(isLocal: Bool, connectionComplete: Bool, hasPassword: Bool, hasSecretKey: Bool) {
        needsPassword = !hasPassword
        needsConnectionEdit = !isLocal && !connectionComplete
        needsSecretKey = !isLocal && !hasSecretKey
    }

    /// Everything Unlock needs is in memory or the Keychain.
    public var isReady: Bool { !needsPassword && !needsSecretKey && !needsConnectionEdit }

    /// The Unlock popover can collect what is missing (password and/or secret key).
    public var canPromptInline: Bool { !needsConnectionEdit && (needsPassword || needsSecretKey) }

    /// True when the popover's typed values cover everything that is missing.
    public func canSubmit(typedPassword: String, typedSecretKey: String) -> Bool {
        guard !needsConnectionEdit else { return false }
        if needsPassword && typedPassword.isEmpty { return false }
        if needsSecretKey && typedSecretKey.isEmpty { return false }
        return true
    }

    /// Card detail when Unlock (menu bar or window) stops at a missing secret key.
    public static let secretKeyMissingDetail =
        "The saved S3 secret access key is missing. Click Unlock and enter it with the vault password."

    /// Note shown in the Unlock popover above the secret key field.
    public static let secretKeyMissingNote =
        "The saved S3 secret access key is missing from the Keychain. Enter it once; it is saved again after unlocking."
}
