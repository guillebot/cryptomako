import CryptoMakoShared
import CryptoMakoVault
import FileProvider
import Foundation
import OSLog

final class VaultEnumerator: NSObject, NSFileProviderEnumerator {
    private let dirId: String
    /// Must be the **exact** `itemIdentifier` of this container so children's
    /// `parentItemIdentifier` matches (FPFS disconnects on mismatch — e.g. `d:id` vs `d:/id`).
    private let containerIdentifier: NSFileProviderItemIdentifier
    private let index: VaultIndex
    private let tracker: RemoteChangeTracker
    private var task: Task<Void, Never>?

    init(
        dirId: String,
        containerIdentifier: NSFileProviderItemIdentifier,
        index: VaultIndex,
        tracker: RemoteChangeTracker
    ) {
        self.dirId = dirId
        self.containerIdentifier = containerIdentifier
        self.index = index
        self.tracker = tracker
    }

    func invalidate() {
        task?.cancel()
        task = nil
    }

    /// Vault nodes of one folder → File Provider items (symlinks are not shown).
    static func items(
        for nodes: [VaultNode],
        dirId: String,
        containerIdentifier: NSFileProviderItemIdentifier
    ) -> [VaultItem] {
        var items: [VaultItem] = []
        for node in nodes {
            switch node.kind {
            case .directory:
                guard let childId = node.dirId else { continue }
                items.append(
                    VaultItem.directory(
                        dirId: childId,
                        parentDirId: dirId,
                        name: node.cleartextName,
                        parentItemIdentifier: containerIdentifier
                    )
                )
            case .file:
                items.append(VaultItem.file(node: node, parentItemIdentifier: containerIdentifier))
            case .symlink:
                continue
            }
        }
        return items
    }

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        task = Task { [dirId, containerIdentifier, index, tracker] in
            do {
                // Always a fresh S3 listing: never serve a folder from an older cache.
                await index.invalidateListing()
                let nodes = try await index.children(of: dirId)
                log.info?.info("enumerate dirId=\(dirId, privacy: .private(mask: .hash)) count=\(nodes.count)")
                let items = Self.items(for: nodes, dirId: dirId, containerIdentifier: containerIdentifier)
                observer.didEnumerate(items)
                // This is now exactly what the system has for this folder: remote
                // changes are diffed against it from here on.
                await tracker.recordEnumeration(dirId: dirId, containerId: containerIdentifier, items: items)
                observer.finishEnumerating(upTo: nil)
            } catch {
                log.error?.error("enumerate failed dirId=\(dirId, privacy: .private(mask: .hash)): \(error.localizedDescription, privacy: .private(mask: .hash))")
                observer.finishEnumeratingWithError(error)
            }
        }
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        // Replicated extensions normally get changes through the working set only;
        // if the system does ask a folder, report adds, updates and deletes for it.
        // Every child is pushed as updated too: a no-op finish once left FPFS stuck on
        // stale directory capabilities (Delete hidden in Finder) after VaultItem updates.
        task = Task { [dirId, containerIdentifier, index, tracker] in
            do {
                await index.invalidateListing()
                let nodes = try await index.children(of: dirId)
                let items = Self.items(for: nodes, dirId: dirId, containerIdentifier: containerIdentifier)
                let known = await tracker.known(dirId: dirId) ?? [:]
                let diff = RemoteChangeDiff.diff(known: known, current: RemoteChangeTracker.children(of: items))
                if !diff.deleted.isEmpty {
                    observer.didDeleteItems(withIdentifiers: diff.deleted.map { NSFileProviderItemIdentifier($0) })
                }
                if !items.isEmpty {
                    observer.didUpdate(items)
                }
                await tracker.recordEnumeration(dirId: dirId, containerId: containerIdentifier, items: items)
                observer.finishEnumeratingChanges(upTo: Self.makeAnchor(), moreComing: false)
            } catch {
                log.error?.error(
                    "enumerateChanges failed dirId=\(dirId, privacy: .private(mask: .hash)): \(error.localizedDescription, privacy: .private(mask: .hash))"
                )
                observer.finishEnumeratingWithError(error)
            }
        }
    }

    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        completionHandler(Self.makeAnchor())
    }

    private static func makeAnchor() -> NSFileProviderSyncAnchor {
        let stamp = String(Date().timeIntervalSince1970)
        return NSFileProviderSyncAnchor(Data(stamp.utf8))
    }
}


/// workingSet / trashContainer must enumerate without throwing. We permanent-delete
/// on Delete (no soft trash inventory), so both containers stay empty.
final class EmptyVaultEnumerator: NSObject, NSFileProviderEnumerator {
    func invalidate() {}

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        observer.finishEnumerating(upTo: nil)
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        observer.finishEnumeratingChanges(upTo: anchor, moreComing: false)
    }

    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        completionHandler(NSFileProviderSyncAnchor(Data("empty".utf8)))
    }
}
