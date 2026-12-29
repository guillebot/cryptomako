import Foundation

/// What the Unlock prompt holds while it is up: what to ask for and what the user typed.
///
/// 1.2.18 fix: the prompt was a SwiftUI popover, which AppKit runs as a transient NSPopover
/// that closes as soon as the app loses focus, and every re-open cleared the typed values.
/// Switching apps to copy the secret key threw away the password typed a moment earlier.
/// The prompt is now a sheet on the main window (sheets stay up across app switches) and
/// this draft keeps the typed values until the unlock succeeds, the user cancels, or the
/// prompt is opened for a different vault. Values live only in memory; the normal unlock
/// path saves them to the Keychain after a successful unlock, nowhere else.
public struct UnlockPromptDraft: Equatable, Sendable {
    public private(set) var vaultID: String?
    public private(set) var needs: UnlockPrerequisites
    public var password = ""
    public var secretKey = ""
    public var isPresented = false

    public init() {
        needs = UnlockPrerequisites(isLocal: false, connectionComplete: true, hasPassword: false, hasSecretKey: true)
    }

    /// Open (or re-open) the prompt for a vault. Typed values are kept for the same vault;
    /// a field that is no longer asked for is dropped.
    public mutating func present(_ needs: UnlockPrerequisites, vaultID: String) {
        if self.vaultID != vaultID { clearTyped() }
        self.vaultID = vaultID
        self.needs = needs
        if !needs.needsPassword { password = "" }
        if !needs.needsSecretKey { secretKey = "" }
        isPresented = true
    }

    /// True when the typed values cover everything that is missing.
    public var canSubmit: Bool { needs.canSubmit(typedPassword: password, typedSecretKey: secretKey) }

    /// Values to hand to the vault when Unlock is clicked; nil when something is still missing.
    /// Closes the prompt but keeps the values, so a failed attempt can re-open it filled in.
    public mutating func submit() -> (password: String?, secretKey: String?)? {
        guard canSubmit else { return nil }
        isPresented = false
        return (password.isEmpty ? nil : password, secretKey.isEmpty ? nil : secretKey)
    }

    /// The unlock attempt finished. Pass what is still missing to re-open the prompt with the
    /// typed values kept; nil (success, or nothing the prompt can ask for) forgets them.
    public mutating func attemptFinished(reopenWith needs: UnlockPrerequisites?) {
        if let needs, needs.canPromptInline, let vaultID {
            present(needs, vaultID: vaultID)
        } else {
            clearTyped()
        }
    }

    /// Cancel: close the prompt and forget what was typed.
    public mutating func cancel() {
        isPresented = false
        clearTyped()
    }

    private mutating func clearTyped() {
        password = ""
        secretKey = ""
    }
}
