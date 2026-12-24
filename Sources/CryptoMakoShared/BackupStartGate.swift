import Foundation

/// Why the Backup / Sync start buttons cannot run right now, as user-facing copy.
///
/// The Backup tab used to disable "Backup all" (or bail out inside
/// `startBackupSync`) without saying why; the reason only landed in the Vault
/// tab's status line, so on the Backup tab the button looked like it did nothing.
public enum BackupStartGate {
    /// `nil` when a run can start. Checked in the same order the start path does.
    public static func disabledReason(
        isUnlocked: Bool,
        hasSources: Bool,
        isRunning: Bool,
        hasPendingGroups: Bool = false,
        isSyncMode: Bool
    ) -> String? {
        let verb = isSyncMode ? "Sync" : "Backup"
        if isRunning || hasPendingGroups {
            return "A \(verb) is already running. Progress is under Last transfer above; use Cancel to stop it."
        }
        if !isUnlocked {
            return "Unlock the vault (Vault tab) to start a \(verb)."
        }
        if !hasSources {
            return "Add a folder or SMB share to start a \(verb)."
        }
        return nil
    }

    /// Why a queued destination group could not start when dequeued by
    /// `runNextBackupGroup`, or `nil` when the vault has an unlocked active session.
    public static func groupUnavailableReason(
        vaultName: String?,
        isUnlocked: Bool,
        hasActiveSession: Bool,
        isSyncMode: Bool
    ) -> String? {
        if isUnlocked && hasActiveSession {
            return nil
        }
        let verb = isSyncMode ? "sync" : "backup"
        let target = vaultName.map { "“\($0)”" } ?? "The destination vault"
        if !isUnlocked {
            return "\(target) is locked — unlock it on the Vaults tab to start the \(verb)."
        }
        return "\(target) has no active session — lock and unlock it on the Vaults tab, then retry the \(verb)."
    }

    /// Prefix for a start that was refused after the click (SMB share not
    /// mounted, overlapping folders, …), shown on the Backup tab in red.
    public static func startFailedMessage(_ reason: String, isSyncMode: Bool) -> String {
        let verb = isSyncMode ? "Sync" : "Backup"
        let trimmed = reason.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty
            ? "\(verb) did not start."
            : "\(verb) did not start: \(trimmed)"
    }
}
