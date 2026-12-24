import CryptoMakoS3
import CryptoMakoVault
import CryptoMakoShared
import FileProvider
import Foundation
import UniformTypeIdentifiers

/// Replicated File Provider over a Cryptomator format-8 vault on **remote** S3.
///
/// Decryption happens here, in-process. Finder never sees ciphertext.
///
/// **Remote-only writes:** `createItem` / `modifyItem` / `deleteItem` report success
/// only after `ObjectStore.putObject` / `deleteObject` succeeds on MinIO/S3.
/// Returning success without a remote put previously allowed rclone to fill
/// `~/Library/CloudStorage/CryptoMako-CryptoMako` with ~74GB of local-only
/// `backupsfotosfamilia` while the S3 vault still had only fixtures — that must
/// never happen again.
final class FileProviderExtension: NSObject, NSFileProviderReplicatedExtension {
    private let domain: NSFileProviderDomain
    private let index: VaultIndex
    private let refresher: CapabilityRefresher
    private let tracker: RemoteChangeTracker

    required init(domain: NSFileProviderDomain) {
        self.domain = domain
        self.index = VaultIndex(domainIdentifier: domain.identifier.rawValue)
        self.refresher = CapabilityRefresher(domain: domain)
        self.tracker = RemoteChangeTracker(
            domain: domain,
            url: VaultProfilesStore.stateFiles(forDomainIdentifier: domain.identifier.rawValue).remoteChanges
        )
        super.init()
        startBackgroundWork()
    }

    /// Tests only: an injected index (in-memory vault, injected lock state) and no
    /// background work (no polling, temp-file sweep or working-set signal).
    init(domain: NSFileProviderDomain, index: VaultIndex, remoteChangesURL: URL?) {
        self.domain = domain
        self.index = index
        self.refresher = CapabilityRefresher(domain: domain)
        self.tracker = RemoteChangeTracker(domain: domain, url: remoteChangesURL)
        super.init()
    }

    private func startBackgroundWork() {
        let domain = self.domain
        // Remote changes (other devices) reach Finder only through the working set:
        // poll while this process lives (see RemotePollPolicy).
        Task { [tracker] in await tracker.startPolling() }
        // Leftover cleartext/ciphertext temp files from an interrupted transfer (age-gated
        // so a transfer of another domain in this process is never touched).
        Task.detached { NoTracesTempFiles.sweep(othersBusy: true) }
        // Ask fileproviderd for working-set changes once per launch. A no-op when
        // the anchor is current; after an upgrade it starts the capability refresh
        // for items the system already stores (see WorkingSetRefresh).
        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "?"
        let st = CapabilityRefreshState.load(from: refresher.files.capabilityRefresh)
        log.info?.notice("extension started v\(version, privacy: .public); capability refresh needed=\(st.needsRefresh(revision: FileProviderCapabilitySets.metadataRevision), privacy: .public) state=\(st.completedRevision ?? "none", privacy: .public) gen \(st.completedGeneration, privacy: .public)/\(st.requestedGeneration, privacy: .public)")
        Task.detached {
            try? await Task.sleep(nanoseconds: 3_000_000_000)
            do {
                try await NSFileProviderManager(for: domain)?.signalEnumerator(for: .workingSet)
                log.info?.notice("extension: signalled working set after launch")
            } catch {
                log.error?.error("extension: signalEnumerator(.workingSet) failed: \(LogRedaction.describe(error), privacy: .public)")
            }
        }
    }

    func invalidate() {
        Task { [tracker] in await tracker.stopPolling() }
        Task { await index.invalidate() }
    }

    // MARK: - Reads

    func item(
        for identifier: NSFileProviderItemIdentifier,
        request: NSFileProviderRequest,
        completionHandler: @escaping (NSFileProviderItem?, Error?) -> Void
    ) -> Progress {
        run { [domain, index, tracker] in
            // System containers are not vault nodes; returning noSuchItem here
            // breaks trash / working-set bookkeeping and contributes to Finder -36.
            if identifier == .trashContainer {
                completionHandler(VaultItem.trashContainerItem(), nil)
                return
            }
            if identifier == .workingSet {
                completionHandler(VaultItem.workingSetItem(), nil)
                return
            }
            guard let parsed = ItemID.parse(identifier) else {
                throw NSFileProviderError(.noSuchItem)
            }
            switch parsed {
            case .root:
                completionHandler(VaultItem.root(displayName: domain.displayName), nil)
            case .directory(let dirId, let knownParent):
                await tracker.touch(dirId: dirId, containerId: identifier)
                let info = try await index.directoryInfo(dirId: dirId, hintParent: knownParent)
                guard let info else {
                    throw NSFileProviderError(.noSuchItem)
                }
                // Use full d:<grandparent>/<parent> when known — `d:/<parent>` alone
                // desyncs FPFS and yields parentItemNotYetPropagated / Finder -36.
                let parentItem = try await Self.fullDirectoryIdentifier(
                    dirId: info.parentDirId,
                    index: index
                )
                completionHandler(
                    VaultItem.directory(
                        dirId: dirId,
                        parentDirId: info.parentDirId,
                        name: info.name,
                        parentItemIdentifier: parentItem
                    ),
                    nil
                )
            case .file(let parentDirId, let cipherName):
                await tracker.touch(dirId: parentDirId)
                guard let node = try await index.file(parentDirId: parentDirId, cipherName: cipherName) else {
                    throw NSFileProviderError(.noSuchItem)
                }
                let parentItem = try await Self.fullDirectoryIdentifier(
                    dirId: parentDirId,
                    index: index
                )
                completionHandler(VaultItem.file(node: node, parentItemIdentifier: parentItem), nil)
            }
        } onError: { error in
            completionHandler(nil, error)
        }
    }

    func fetchContents(
        for itemIdentifier: NSFileProviderItemIdentifier,
        version requestedVersion: NSFileProviderItemVersion?,
        request: NSFileProviderRequest,
        completionHandler: @escaping (URL?, NSFileProviderItem?, Error?) -> Void
    ) -> Progress {
        // Download-shaped Progress (not runUpload) so Finder shows downloading/receiving.
        return runDownload(byteCount: 1, fileName: nil, body: { [index] _ in
            guard case .file(let parentDirId, let cipherName)? = ItemID.parse(itemIdentifier) else {
                throw NSFileProviderError(.noSuchItem)
            }
            guard let node = try await index.file(parentDirId: parentDirId, cipherName: cipherName) else {
                throw NSFileProviderError(.noSuchItem)
            }
            let session = try await index.session()
            let destination = FileManager.default.temporaryDirectory
                .appendingPathComponent("cryptomako-\(UUID().uuidString)")
            do {
                try await session.fetch(node: node, to: destination)
            } catch {
                // Never leave a partial cleartext download behind.
                try? FileManager.default.removeItem(at: destination)
                throw error
            }
            // Cleartext size on disk — not ciphertext `node.size`.
            let size = (try? destination.resourceValues(forKeys: [.fileSizeKey]).fileSize).map(Int64.init) ?? (node.size ?? 0)
            TransferMetrics.recordDownload(bytes: size, vaultID: session.metricsVaultID)
            // Mirror item(for:): full d:<grandparent>/<parent> — short d:/<parent>
            // desyncs FPFS (parentItemNotYetPropagated → materializationFailed).
            let parentItem = try await Self.fullDirectoryIdentifier(
                dirId: parentDirId,
                index: index
            )
            completionHandler(
                destination,
                VaultItem.file(
                    node: node,
                    parentItemIdentifier: parentItem,
                    documentSize: NSNumber(value: size),
                    downloaded: true
                ),
                nil
            )
        }, onError: { error in
            completionHandler(nil, nil, error)
        })
    }

    func enumerator(
        for containerItemIdentifier: NSFileProviderItemIdentifier,
        request: NSFileProviderRequest
    ) throws -> NSFileProviderEnumerator {
        // Required system containers — must not throw (Finder Trash / FPFS sync).
        if containerItemIdentifier == .trashContainer {
            return EmptyVaultEnumerator()
        }
        if containerItemIdentifier == .workingSet {
            return WorkingSetEnumerator(refresher: refresher, index: index, domainDisplayName: domain.displayName, tracker: tracker)
        }
        switch ItemID.parse(containerItemIdentifier) {
        case .root:
            return VaultEnumerator(
                dirId: "",
                containerIdentifier: .rootContainer,
                index: index,
                tracker: tracker
            )
        case .directory(let dirId, _):
            return VaultEnumerator(
                dirId: dirId,
                containerIdentifier: containerItemIdentifier,
                index: index,
                tracker: tracker
            )
        default:
            throw NSFileProviderError(.noSuchItem)
        }
    }

    // MARK: - Writes (remote commit required)

    func createItem(
        basedOn itemTemplate: NSFileProviderItem,
        fields: NSFileProviderItemFields,
        contents url: URL?,
        options: NSFileProviderCreateItemOptions = [],
        request: NSFileProviderRequest,
        completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void
    ) -> Progress {
        let hintedSize: Int64 = {
            if let url,
               let n = try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize {
                return Int64(n)
            }
            return 1
        }()
        return runUpload(byteCount: max(hintedSize, 1), fileName: itemTemplate.filename, body: { [index] progress in
            let session = try await index.session()
            let parentDirId = try Self.parentDirId(from: itemTemplate.parentItemIdentifier)
            let name = itemTemplate.filename

            if itemTemplate.contentType?.conforms(to: .folder) == true {
                let node: VaultNode
                do {
                    node = try await session.createDirectory(parentDirId: parentDirId, cleartextName: name)
                } catch VaultError.alreadyExists {
                    // The folder is already in the vault (e.g. a pending import after a
                    // re-import while locked): link to it instead of failing forever.
                    guard let existing = try await ExistingItemLink.existingDirectory(
                        session: session, parentDirId: parentDirId, name: name
                    ) else {
                        throw NSFileProviderError(.filenameCollision)
                    }
                    log.info?.notice("createItem: folder already exists remotely; linked to the existing folder")
                    node = existing
                }
                await index.invalidateListing()
                completionHandler(
                    VaultItem.directory(
                        dirId: node.dirId ?? "",
                        parentDirId: parentDirId,
                        name: name,
                        parentItemIdentifier: itemTemplate.parentItemIdentifier
                    ),
                    [],
                    false,
                    nil
                )
                return
            }

            guard let url else {
                // Empty file create: write zero bytes remotely.
                let empty = FileManager.default.temporaryDirectory
                    .appendingPathComponent("cryptomako-empty-\(UUID().uuidString)")
                FileManager.default.createFile(atPath: empty.path, contents: Data(), attributes: nil)
                defer { try? FileManager.default.removeItem(at: empty) }
                let node: VaultNode
                do {
                    node = try await session.createOrOverwriteFile(
                        parentDirId: parentDirId,
                        cleartextName: name,
                        contentsURL: empty,
                        condition: .ifNoneMatch
                    )
                } catch VaultError.conflict {
                    if let same = try await ExistingItemLink.existingFileIfSameContent(
                        session: session, parentDirId: parentDirId, name: name, contentsURL: empty
                    ) {
                        node = same
                    } else {
                        node = try await session.saveConflictCopy(parentDirId: parentDirId, originalName: name, contentsURL: empty)
                    }
                }
                await index.invalidateListing()
                completionHandler(VaultItem.file(node: node, parentItemIdentifier: itemTemplate.parentItemIdentifier), [], false, nil)
                return
            }

            let node: VaultNode
            do {
                // A file that appeared on the server meanwhile is never overwritten.
                node = try await session.createOrOverwriteFile(
                    parentDirId: parentDirId,
                    cleartextName: name,
                    contentsURL: url,
                    condition: .ifNoneMatch
                )
            } catch VaultError.conflict {
                if let same = try await ExistingItemLink.existingFileIfSameContent(
                    session: session, parentDirId: parentDirId, name: name, contentsURL: url
                ) {
                    // Same name and same content: the same item. Link, don't duplicate.
                    log.info?.notice("createItem: file already exists remotely with the same content; linked")
                    node = same
                } else {
                    log.info?.notice("createItem conflict: name taken on the server, saving a conflict copy")
                    node = try await session.saveConflictCopy(parentDirId: parentDirId, originalName: name, contentsURL: url)
                }
            }
            await index.invalidateListing()
            completionHandler(VaultItem.file(node: node, parentItemIdentifier: itemTemplate.parentItemIdentifier), [], false, nil)
            progress.completedUnitCount = progress.totalUnitCount
        }, onError: { error in
            // Fail closed: never report a local-only success.
            log.error?.error("createItem failed (no remote commit): \(error.localizedDescription, privacy: .private(mask: .hash))")
            completionHandler(nil, [], false, error)
        })
    }

    func modifyItem(
        _ item: NSFileProviderItem,
        baseVersion version: NSFileProviderItemVersion,
        changedFields: NSFileProviderItemFields,
        contents newContents: URL?,
        options: NSFileProviderModifyItemOptions = [],
        request: NSFileProviderRequest,
        completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void
    ) -> Progress {
        log.info?.info(
            "modifyItem name=\(item.filename, privacy: .private(mask: .hash)) fields=\(String(describing: changedFields), privacy: .public) parent=\(item.parentItemIdentifier.rawValue, privacy: .private(mask: .hash))"
        )
        let hintedSize: Int64 = {
            if let newContents,
               let n = try? newContents.resourceValues(forKeys: [.fileSizeKey]).fileSize {
                return Int64(n)
            }
            return 1
        }()
        let emittedID = item.itemIdentifier
        return runUpload(byteCount: max(hintedSize, 1), fileName: item.filename, body: { [index] progress in
            let session = try await index.session()
            guard let parsed = ItemID.parse(emittedID) else {
                throw NSFileProviderError(.noSuchItem)
            }
            var node = try await Self.currentNode(parsed: parsed, session: session, index: index)

            // Even without .allowsTrashing some paths reparent to the trash. Never delete
            // from the bucket here: move the item into "CryptoMako Trash" in the vault.
            // (Finder's own Delete asks for confirmation before deleteItem.)
            if changedFields.contains(.parentItemIdentifier), Self.isTrashIdentifier(item.parentItemIdentifier) {
                log.info?.info("trash via modifyItem → vault trash folder id=\(emittedID.rawValue, privacy: .private(mask: .hash))")
                let moved = try await session.moveToVaultTrash(node)
                ItemAliases.shared.recordMove(emitted: emittedID.rawValue, newNatural: ItemID.naturalRaw(moved))
                await index.invalidateListing()
                completionHandler(try await Self.item(for: moved, index: index), [], false, nil)
                progress.completedUnitCount = progress.totalUnitCount
                return
            }

            // Contents first, at the item's stored key (old name), conditional on the
            // version the system edited; then the rename. Never a second copy.
            if changedFields.contains(.contents), let newContents, node.kind == .file {
                let base = String(data: version.contentVersion, encoding: .utf8) ?? "0"
                let key = node.ciphertextKey
                do {
                    let condition = try await Self.contentEditCondition(baseVersion: base) {
                        try await session.objectExists(key: key)
                    }
                    node = try await session.createOrOverwriteFile(
                        parentDirId: node.parentDirId,
                        cleartextName: node.cleartextName,
                        contentsURL: newContents,
                        existing: node,
                        condition: condition
                    )
                } catch VaultError.conflict {
                    // Changed on another device: keep the server copy, save ours beside it.
                    let targetParent = (try? Self.parentDirId(from: item.parentItemIdentifier)) ?? node.parentDirId
                    let copy = try await session.saveConflictCopy(
                        parentDirId: targetParent,
                        originalName: item.filename,
                        contentsURL: newContents
                    )
                    log.info?.notice("modifyItem conflict: kept server copy, saved ours as a conflict copy")
                    await index.invalidateListing()
                    _ = copy
                    let server = try await Self.currentNode(parsed: parsed, session: session, index: index)
                    completionHandler(try await Self.item(for: server, index: index), [], true, nil)
                    return
                }
            }

            if changedFields.contains(.filename) || changedFields.contains(.parentItemIdentifier) {
                let newParent = try Self.parentDirId(from: item.parentItemIdentifier)
                do {
                    node = try await session.rename(node, toParentDirId: newParent, newName: item.filename)
                } catch VaultError.alreadyExists {
                    throw NSFileProviderError(.filenameCollision)
                }
                ItemAliases.shared.recordMove(emitted: emittedID.rawValue, newNatural: ItemID.naturalRaw(node))
            }

            await index.invalidateListing()
            completionHandler(try await Self.item(for: node, index: index), [], false, nil)
            progress.completedUnitCount = progress.totalUnitCount
        }, onError: { error in
            log.error?.error("modifyItem failed (no remote commit): \(error.localizedDescription, privacy: .private(mask: .hash))")
            completionHandler(nil, [], false, error)
        })
    }

    /// Upload condition for a content edit (security review M4). A real base version
    /// becomes If-Match. Version "0" (or empty) means the system never had a server
    /// version for the item, so nothing proves the edit was made on top of what is in the
    /// bucket now: upload only while the object is still missing (If-None-Match), and
    /// report an existing object as a conflict (a conflict copy is saved) instead of
    /// overwriting it.
    static func contentEditCondition(
        baseVersion: String,
        remoteExists: () async throws -> Bool
    ) async throws -> PutCondition {
        let base = baseVersion.trimmingCharacters(in: .whitespacesAndNewlines)
        guard base == "0" || base.isEmpty else { return .ifMatch(base) }
        if try await remoteExists() {
            throw VaultError.conflict("no known server version for an existing object")
        }
        return .ifNoneMatch
    }

    /// Current vault node behind an identifier (after alias resolution).
    private static func currentNode(parsed: ItemIdentifier, session: VaultSession, index: VaultIndex) async throws -> VaultNode {
        switch parsed {
        case .root:
            throw NSFileProviderError(.noSuchItem)
        case .directory(let dirId, let knownParent):
            return try await resolveDirectory(dirId: dirId, knownParent: knownParent, session: session, index: index)
        case .file(let parentDirId, let cipherName):
            guard let node = try await index.file(parentDirId: parentDirId, cipherName: cipherName) else {
                throw NSFileProviderError(.noSuchItem)
            }
            return node
        }
    }

    /// Item for a node with its full parent identifier (alias-mapped).
    private static func item(for node: VaultNode, index: VaultIndex) async throws -> VaultItem {
        let parentItem = try await fullDirectoryIdentifier(dirId: node.parentDirId, index: index)
        if node.kind == .directory {
            return VaultItem.directory(dirId: node.dirId ?? "", parentDirId: node.parentDirId, name: node.cleartextName, parentItemIdentifier: parentItem)
        }
        return VaultItem.file(node: node, parentItemIdentifier: parentItem)
    }

    func deleteItem(
        identifier: NSFileProviderItemIdentifier,
        baseVersion version: NSFileProviderItemVersion,
        options: NSFileProviderDeleteItemOptions = [],
        request: NSFileProviderRequest,
        completionHandler: @escaping (Error?) -> Void
    ) -> Progress {
        // Large vault folders (photo libraries) need a live Progress heartbeat or
        // Finder kills the provider with Error -36 before remote deletes finish.
        log.info?.info("deleteItem id=\(identifier.rawValue, privacy: .private(mask: .hash))")
        return runLongDelete(label: "Deleting from CryptoMako vault") { [index] progress in
            let session = try await index.session()
            guard let parsed = ItemID.parse(identifier) else {
                throw NSFileProviderError(.noSuchItem)
            }
            try await Self.remoteDelete(
                parsed: parsed,
                session: session,
                index: index,
                onProgress: { progress.pulse() }
            )
            ItemAliases.shared.remove(emitted: identifier.rawValue)
            await index.invalidateListing()
            completionHandler(nil)
        } onError: { error in
            log.error?.error("deleteItem failed: \(error.localizedDescription, privacy: .private(mask: .hash))")
            completionHandler(error)
        }
    }

    // MARK: - Helpers


    private static func isTrashIdentifier(_ id: NSFileProviderItemIdentifier) -> Bool {
        if id == .trashContainer { return true }
        let raw = id.rawValue.lowercased()
        // Defensive: some macOS builds surface trash with alternate raw values.
        return raw == "trash" || raw.hasSuffix("/trash") || raw.contains("trashcontainer")
    }

    private static func remoteDelete(
        parsed: ItemIdentifier,
        session: VaultSession,
        index: VaultIndex,
        onProgress: (@Sendable () -> Void)? = nil
    ) async throws {
        switch parsed {
        case .root:
            throw NSFileProviderError(.noSuchItem)
        case .directory(let dirId, let knownParent):
            let real = try await resolveDirectory(
                dirId: dirId,
                knownParent: knownParent,
                session: session,
                index: index
            )
            try await session.deleteDirectory(node: real, recursive: true, onProgress: onProgress)
        case .file(let parentDirId, let cipherName):
            guard let node = try await index.file(parentDirId: parentDirId, cipherName: cipherName) else {
                throw NSFileProviderError(.noSuchItem)
            }
            try await session.deleteFile(node: node)
            onProgress?()
        }
    }

    /// Resolve a directory's canonical item id including its parent (`d:parent/dir`).
    private static func fullDirectoryIdentifier(
        dirId: String,
        index: VaultIndex
    ) async throws -> NSFileProviderItemIdentifier {
        if dirId.isEmpty { return .rootContainer }
        if let info = try await index.directoryInfo(dirId: dirId, hintParent: nil) {
            return ItemID.directory(dirId: dirId, parentDirId: info.parentDirId)
        }
        return ItemID.directoryIdentifier(dirId: dirId)
    }

    private static func parentDirId(from parent: NSFileProviderItemIdentifier) throws -> String {
        switch ItemID.parse(parent) {
        case .root:
            return ""
        case .directory(let dirId, _):
            return dirId
        default:
            throw NSFileProviderError(.noSuchItem)
        }
    }

    /// Prefer parent embedded in the item id; fall back to DirectoryIndex walk.
    private static func resolveDirectory(
        dirId: String,
        knownParent: String?,
        session: VaultSession,
        index: VaultIndex
    ) async throws -> VaultNode {
        if let knownParent {
            let siblings = try await session.list(dirId: knownParent)
            if let real = siblings.first(where: { $0.dirId == dirId }) {
                return real
            }
            log.error?.error("resolveDirectory miss id=\(dirId, privacy: .private(mask: .hash)) parent=\(knownParent, privacy: .private(mask: .hash))")
        }
        guard let info = try await index.directoryInfo(dirId: dirId, hintParent: knownParent) else {
            throw NSFileProviderError(.noSuchItem)
        }
        let siblings = try await session.list(dirId: info.parentDirId)
        guard let real = siblings.first(where: { $0.dirId == dirId }) else {
            throw NSFileProviderError(.noSuchItem)
        }
        return real
    }

    /// Returns a `Progress` the system can cancel; without one it may kill the
    /// request out from under us on slow links.
    private func run(
        _ body: @escaping () async throws -> Void,
        onError: @escaping (Error) -> Void
    ) -> Progress {
        runUpload(byteCount: 1, fileName: nil, body: { _ in try await body() }, onError: onError)
    }

    /// Upload-shaped Progress so Finder copy sheets track *remote* work.
    /// Note: POSIX writers (rclone) still see local CloudStorage accept speed;
    /// this Progress is what fileproviderd/Finder use for the provider request.
    /// Long recursive deletes need a live Progress or Finder aborts with Error -36.
    private func runLongDelete(
        label: String,
        body: @escaping (Progress) async throws -> Void,
        onError: @escaping (Error) -> Void
    ) -> Progress {
        let progress = Progress(totalUnitCount: 1_000_000)
        progress.kind = .file
        progress.setUserInfoObject(
            Progress.FileOperationKind.receiving,
            forKey: .fileOperationKindKey
        )
        progress.localizedDescription = label
        let task = Task {
            // Keep fileproviderd alive while MinIO deletes crawl a large tree.
            let heartbeat = Task {
                while !Task.isCancelled {
                    try? await Task.sleep(nanoseconds: 1_500_000_000)
                    progress.pulse()
                }
            }
            defer { heartbeat.cancel() }
            do {
                try await body(progress)
                progress.completedUnitCount = progress.totalUnitCount
            } catch {
                onError(error)
                progress.completedUnitCount = progress.totalUnitCount
            }
        }
        progress.cancellationHandler = { task.cancel() }
        return progress
    }

    /// Download-shaped Progress for fetchContents (Finder "downloading" UI).
    private func runDownload(
        byteCount: Int64,
        fileName: String?,
        body: @escaping (Progress) async throws -> Void,
        onError: @escaping (Error) -> Void
    ) -> Progress {
        let total = max(byteCount, 1)
        let progress = Progress(totalUnitCount: total)
        progress.kind = .file
        progress.setUserInfoObject(
            Progress.FileOperationKind.downloading,
            forKey: .fileOperationKindKey
        )
        if let fileName {
            progress.localizedDescription = "Downloading \(fileName) from CryptoMako vault"
        }
        let task = Task {
            do {
                try await body(progress)
                progress.completedUnitCount = total
            } catch {
                onError(error)
                progress.completedUnitCount = total
            }
        }
        progress.cancellationHandler = { task.cancel() }
        return progress
    }

    private func runUpload(
        byteCount: Int64,
        fileName: String?,
        body: @escaping (Progress) async throws -> Void,
        onError: @escaping (Error) -> Void
    ) -> Progress {
        let total = max(byteCount, 1)
        let progress = Progress(totalUnitCount: total)
        progress.kind = .file
        progress.setUserInfoObject(
            Progress.FileOperationKind.uploading,
            forKey: .fileOperationKindKey
        )
        if let fileName {
            progress.localizedDescription = "Uploading \(fileName) to CryptoMako vault"
        }
        let task = Task {
            do {
                try await body(progress)
                progress.completedUnitCount = total
            } catch {
                onError(error)
                progress.completedUnitCount = total
            }
        }
        progress.cancellationHandler = { task.cancel() }
        return progress
    }
}

private extension Progress {
    /// Advance without racing past totalUnitCount so Finder keeps the operation alive.
    func pulse() {
        let next = completedUnitCount + 1
        if next >= totalUnitCount {
            totalUnitCount += 1_000_000
        }
        completedUnitCount = next
    }
}
