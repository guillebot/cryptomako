import Foundation
import OSLog

// MARK: - Leave no traces when locked (1.2.10)

/// Per-vault "Leave no traces when locked" (vaults.json key `removeFromMacWhenLocked`,
/// kept so 1.2.3+ profiles migrate as-is: a vault that had "Remove from Mac when
/// locked" on now gets the full clean-up). Same behavior as CryptoMako iOS:
/// a manual Lock asks first; automatic locks (quit, sleep, launch clean-up) don't ask.
/// Unsynced edits are waited for, never dropped. The bucket is never touched.
public enum LeaveNoTraces {
    public static let settingTitle = "Leave no traces when locked"

    public static let settingHelp = """
        When this vault locks (Lock, quitting CryptoMako, or the Mac going to sleep), CryptoMako waits for \
        changes to finish uploading, then erases what this vault left on this Mac: downloaded copies, \
        Finder's folder listings and Spotlight entries for this vault, cached state, temporary files, \
        transfer history and Quick Look thumbnails. Its caches are also kept out of Time Machine. \
        Nothing is deleted from the bucket. \
        Limits: copies you already opened, shared or exported to other apps (and their recent-items \
        lists) are out of reach; Time Machine backups and APFS snapshots taken while files were \
        downloaded, swap, and SSD wear-leveling can still hold old data (SSDs can't be securely \
        overwritten). Use FileVault.
        """

    /// What the Lock confirmation lists.
    public static let erasedItems: [String] = [
        "Downloaded copies of this vault's files in Finder",
        "Finder's folder listings and Spotlight entries for this vault",
        "Quick Look thumbnails (macOS rebuilds them for other files)",
        "Cached state, temporary files and transfer history",
    ]

    public static let limitsNote = """
        Not reachable: copies already opened, shared or exported to other apps; Time Machine \
        backups or APFS snapshots made while files were downloaded; swap; SSD wear-leveling.
        """

    /// Why a vault is locking.
    public enum Trigger: Equatable, Sendable {
        case manual
        case quit
        case sleep
        /// Clean-up of a vault that is already locked (launch, wake).
        case cleanup

        /// Only a manual Lock asks before erasing (like iOS).
        public var asksToConfirm: Bool { self == .manual }
        /// Uploads still pending after the wait: manual/quit ask; sleep and clean-up
        /// can't, so they lock keeping changes on the Mac and retry the clean-up later.
        public var canAskAboutPending: Bool { self == .manual || self == .quit }
        /// How long to wait for uploads before asking / giving up (seconds).
        public var uploadWait: TimeInterval {
            switch self {
            case .manual, .quit: return 45
            case .sleep: return 15
            case .cleanup: return 0
            }
        }
        /// Brief grace period for fileproviderd to hand over any freshly-saved local
        /// change after in-flight uploads drain (seconds).
        public var stabilizationWait: TimeInterval {
            switch self {
            case .manual, .quit: return 8
            case .sleep: return 5
            case .cleanup: return 0
            }
        }
    }
}

/// Temp files this app writes that can hold vault data (decrypted or encrypted):
/// `cryptomako-*` (downloads, encrypts, copies) and `fuse-<UUID>` (Sync volume).
public enum NoTracesTempFiles {
    /// While another vault is transferring, only files untouched for this long go.
    public static let busyMinAge: TimeInterval = 10 * 60

    public static func matches(_ name: String) -> Bool {
        name.hasPrefix("cryptomako-") || FuseTempFiles.matchesPattern(name)
    }

    /// Pure selection. `othersBusy`: some transfer (any vault) is still running.
    public static func namesToDelete(entries: [(name: String, modified: Date)], now: Date, othersBusy: Bool) -> [String] {
        entries.compactMap { e in
            guard matches(e.name) else { return nil }
            if othersBusy, now.timeIntervalSince(e.modified) < busyMinAge { return nil }
            return e.name
        }
    }

    @discardableResult
    public static func sweep(in directory: URL = FileManager.default.temporaryDirectory, othersBusy: Bool, now: Date = Date()) -> Int {
        let fm = FileManager.default
        guard let urls = try? fm.contentsOfDirectory(at: directory, includingPropertiesForKeys: [.contentModificationDateKey], options: []) else { return 0 }
        var entries: [(name: String, modified: Date)] = []
        var byName: [String: URL] = [:]
        for u in urls {
            let m = (try? u.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate ?? .distantPast
            entries.append((u.lastPathComponent, m))
            byName[u.lastPathComponent] = u
        }
        var n = 0
        for name in namesToDelete(entries: entries, now: now, othersBusy: othersBusy) {
            if let u = byName[name], (try? fm.removeItem(at: u)) != nil { n += 1 }
        }
        return n
    }
}

/// Time Machine exclusion (sticky, on the directory, so atomic file rewrites inside keep it).
public enum BackupExclusion {
    @discardableResult
    public static func exclude(_ url: URL) -> Bool {
        var u = url
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        return (try? u.setResourceValues(values)) != nil
    }

    public static func isExcluded(_ url: URL) -> Bool {
        (try? url.resourceValues(forKeys: [.isExcludedFromBackupKey]))?.isExcludedFromBackup ?? false
    }
}
