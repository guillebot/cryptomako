import Foundation

// MARK: - Remote change sync (pure, shared by the File Provider extension and tests)

/// What the File Provider extension last told fileproviderd about one vault folder.
///
/// With `NSFileProviderReplicatedExtension`, fileproviderd keeps its own copy of
/// every folder it has listed and only asks for changes through the working set.
/// Before 1.2.9 the working set never reported remote adds or deletes, so a file
/// written by another device (Windows backup, iPhone, Linux) never reached Finder
/// until the domain was removed and re-added ("Refresh Finder"). The ledger lets the
/// extension diff a fresh S3 listing against what the system already has.
public struct KnownDirectory: Codable, Equatable, Sendable {
    /// Vault folder ID ("" = vault root).
    public var dirId: String
    /// Exact `itemIdentifier` the folder was enumerated under (children's parent).
    public var containerId: String
    /// Child item identifier → version string (see `RemoteChangeDiff.version`).
    public var children: [String: String]
    /// Last time this folder was listed (enumeration or poll).
    public var listedAt: Date
    /// Last time Finder showed interest (enumeration, item lookup). Drives poll priority.
    public var activeAt: Date

    public init(dirId: String, containerId: String, children: [String: String], listedAt: Date, activeAt: Date) {
        self.dirId = dirId
        self.containerId = containerId
        self.children = children
        self.listedAt = listedAt
        self.activeAt = activeAt
    }
}

public struct DirectoryDiff: Equatable, Sendable {
    /// New or changed child identifiers.
    public var upserted: [String]
    /// Child identifiers the system has that the remote no longer lists.
    public var deleted: [String]
    public var isEmpty: Bool { upserted.isEmpty && deleted.isEmpty }

    public init(upserted: [String] = [], deleted: [String] = []) {
        self.upserted = upserted
        self.deleted = deleted
    }
}

public enum RemoteChangeDiff {
    /// Version string of a folder child. Anything Finder shows must be in it.
    /// Names are stored hashed: the ledger never holds cleartext file names (1.2.10).
    public static func fileVersion(name: String, eTag: String?, size: Int64?) -> String {
        "f|\(eTag ?? "-")|\(size.map(String.init) ?? "-")|\(nameHash(name))"
    }

    public static func directoryVersion(name: String) -> String {
        "d|\(nameHash(name))"
    }

    /// 64-bit FNV-1a of the UTF-8 name, hex. Change detection only, not a security hash.
    public static func nameHash(_ name: String) -> String {
        var h: UInt64 = 0xcbf2_9ce4_8422_2325
        for b in name.utf8 {
            h ^= UInt64(b)
            h = h &* 0x0000_0100_0000_01b3
        }
        return String(h, radix: 16)
    }

    /// Pure diff of one folder: what the system knows vs. a fresh remote listing.
    public static func diff(known: [String: String], current: [String: String]) -> DirectoryDiff {
        var out = DirectoryDiff()
        for (id, version) in current where known[id] != version {
            out.upserted.append(id)
        }
        for id in known.keys where current[id] == nil {
            out.deleted.append(id)
        }
        out.upserted.sort()
        out.deleted.sort()
        return out
    }
}

/// Per-domain ledger persisted in the app group.
public struct RemoteChangeLedger: Codable, Equatable, Sendable {
    public static let formatVersion = 1
    /// Folders polled per pass (most recently active first).
    public static let maxPolledDirectories = 64
    /// Folders remembered at all (LRU by `activeAt`).
    public static let maxDirectories = 512

    public var version: Int = RemoteChangeLedger.formatVersion
    /// Random per ledger. A working-set anchor from another epoch means the system's
    /// copy predates this ledger.
    public var epoch: String
    /// Bumped every time changes are reported.
    public var seq: Int = 0
    /// False until the system's copy was re-imported once under this ledger
    /// (upgrade from <= 1.2.8 or lost ledger: we cannot know what the system has).
    public var seeded: Bool = false
    public var dirs: [String: KnownDirectory] = [:]

    public init(epoch: String = UUID().uuidString) {
        self.epoch = epoch
    }

    /// Records a fresh listing (enumeration or committed poll) of one folder.
    public mutating func record(dirId: String, containerId: String, children: [String: String], at now: Date) {
        let active = max(dirs[dirId]?.activeAt ?? now, now)
        dirs[dirId] = KnownDirectory(dirId: dirId, containerId: containerId, children: children, listedAt: now, activeAt: active)
        prune()
    }

    /// Finder looked at this folder (or an item in it): poll it first.
    public mutating func touch(dirId: String, at now: Date) {
        guard var d = dirs[dirId] else { return }
        d.activeAt = max(d.activeAt, now)
        dirs[dirId] = d
    }

    /// Forget a folder (deleted remotely) and every folder below it that we know.
    public mutating func forget(dirIds: Set<String>) {
        for id in dirIds { dirs[id] = nil }
    }

    /// Folders to list on a poll pass: most recently active first, root always.
    public func directoriesToPoll(limit: Int = RemoteChangeLedger.maxPolledDirectories) -> [KnownDirectory] {
        let sorted = dirs.values.sorted {
            if $0.dirId.isEmpty != $1.dirId.isEmpty { return $0.dirId.isEmpty }
            if $0.activeAt != $1.activeAt { return $0.activeAt > $1.activeAt }
            return $0.dirId < $1.dirId
        }
        return Array(sorted.prefix(max(limit, 0)))
    }

    private mutating func prune() {
        guard dirs.count > Self.maxDirectories else { return }
        let keep = directoriesToPoll(limit: Self.maxDirectories)
        dirs = Dictionary(uniqueKeysWithValues: keep.map { ($0.dirId, $0) })
    }

    // MARK: Anchors

    static let anchorPrefix = "rs|"

    /// Working-set anchor for the remote-change part: `rs|<epoch>|<seq>`.
    public var anchor: Data { Data("\(Self.anchorPrefix)\(epoch)|\(seq)".utf8) }

    public enum AnchorKind: Equatable, Sendable {
        /// One of ours, from this ledger.
        case current(seq: Int)
        /// Ours, but from another ledger (lost or replaced app-group file).
        case otherEpoch
        /// Capability-refresh / legacy (<= 1.2.8) anchor.
        case legacy
    }

    public func kind(of anchor: Data) -> AnchorKind {
        guard let s = String(data: anchor, encoding: .utf8), s.hasPrefix(Self.anchorPrefix) else { return .legacy }
        let parts = s.dropFirst(Self.anchorPrefix.count).split(separator: "|", omittingEmptySubsequences: false)
        guard parts.count == 2, let n = Int(parts[1]) else { return .legacy }
        return String(parts[0]) == epoch ? .current(seq: n) : .otherEpoch
    }

    // MARK: Persistence

    public static func load(from url: URL?) -> RemoteChangeLedger? {
        guard let url, let data = try? Data(contentsOf: url),
              let ledger = try? JSONDecoder().decode(RemoteChangeLedger.self, from: data),
              ledger.version == formatVersion
        else { return nil }
        return ledger
    }

    public func save(to url: URL?) {
        guard let url, let data = try? JSONEncoder().encode(self) else { return }
        try? data.write(to: url, options: .atomic)
    }
}

/// How often the extension polls the remote while a vault is unlocked.
///
/// 30 s after activity, stretching to 60 s while nothing changes; errors (offline,
/// server down, locked) back off to 5 min. Any change or Finder enumeration snaps
/// back to 30 s. The app also pings every 60 s, which wakes an extension that
/// fileproviderd has suspended; a ping inside `minimumGap` of the last pass is a no-op.
public struct RemotePollPolicy: Equatable, Sendable {
    public static let baseInterval: TimeInterval = 30
    public static let idleInterval: TimeInterval = 60
    public static let errorCeiling: TimeInterval = 300
    public static let minimumGap: TimeInterval = 15
    public static let appKeepAlive: TimeInterval = 60

    public enum Outcome: Equatable, Sendable { case changed, unchanged, failed }

    public private(set) var interval: TimeInterval = RemotePollPolicy.baseInterval
    private var unchangedStreak = 0

    public init() {}

    public mutating func note(_ outcome: Outcome) {
        switch outcome {
        case .changed:
            unchangedStreak = 0
            interval = Self.baseInterval
        case .unchanged:
            unchangedStreak += 1
            // Two quiet passes at 30 s, then 60 s.
            interval = unchangedStreak >= 2 ? Self.idleInterval : Self.baseInterval
        case .failed:
            interval = min(max(interval, Self.baseInterval) * 2, Self.errorCeiling)
        }
    }

    /// Finder enumerated something: the user is looking, poll soon.
    public mutating func noteActivity() {
        unchangedStreak = 0
        interval = Self.baseInterval
    }

    /// Whether a pass may run `elapsed` seconds after the previous one.
    public static func shouldRun(elapsedSinceLastPass: TimeInterval?, force: Bool) -> Bool {
        if force { return true }
        guard let elapsed = elapsedSinceLastPass else { return true }
        return elapsed >= minimumGap
    }
}
