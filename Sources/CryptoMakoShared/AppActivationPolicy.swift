/// Whether CryptoMako shows in the Dock and Cmd-Tab (regular) or only in the menu bar (accessory).
///
/// The app is a menu-bar app, but while a window is up (main window, Settings, a sheet host,
/// an open panel, About) the user expects to Cmd-Tab back to it, e.g. while copying values
/// from another app into Add Vault. Kept AppKit-free so the decision is unit-testable.
public enum AppActivationMode: Equatable, Sendable {
    case regular
    case accessory
}

/// What the policy needs to know about one window in NSApp.windows.
public struct ActivationWindowState: Equatable, Sendable {
    /// NSWindow.isVisible (true while ordered in, even if covered or on another Space).
    public var isVisible: Bool
    /// Minimized to the Dock: still the user's window, restored from the Dock icon.
    public var isMiniaturized: Bool
    /// A titled, user-facing window. False for the status item's NSStatusBarWindow, menus,
    /// popovers, tooltips and OS helper windows (TextInputUI), which never count.
    public var isUserFacing: Bool
    /// A sheet. Sheets are represented by their parent window, so they never count alone.
    public var isSheet: Bool

    public init(isVisible: Bool, isMiniaturized: Bool, isUserFacing: Bool, isSheet: Bool = false) {
        self.isVisible = isVisible
        self.isMiniaturized = isMiniaturized
        self.isUserFacing = isUserFacing
        self.isSheet = isSheet
    }
}

public enum AppActivationPolicyDecision {
    /// Whether any window should keep the app in the Dock / Cmd-Tab.
    public static func hasUserWindow(_ windows: [ActivationWindowState]) -> Bool {
        windows.contains { $0.isUserFacing && !$0.isSheet && ($0.isVisible || $0.isMiniaturized) }
    }

    /// - Parameters:
    ///   - windows: every window the app owns.
    ///   - appIsHidden: Cmd-H. Hidden windows report not visible; dropping to accessory then would
    ///     remove the app from Cmd-Tab, the only way to unhide it, so the current mode is kept.
    ///   - awaitingWindow: a window was requested but none exists yet; the Dock icon is the fallback
    ///     route to a fresh WindowGroup window (reopen event), so stay regular until it appears.
    ///   - current: the policy in effect now.
    public static func policy(
        windows: [ActivationWindowState],
        appIsHidden: Bool,
        awaitingWindow: Bool,
        current: AppActivationMode
    ) -> AppActivationMode {
        if appIsHidden { return current }
        if awaitingWindow { return .regular }
        return hasUserWindow(windows) ? .regular : .accessory
    }
}
