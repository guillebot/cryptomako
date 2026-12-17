import CryptomatorCryptoLib
import Foundation
import CryptoMakoS3
import CryptoMakoShared

extension VaultSession {
    /// Creates a directory in the vault. Durable only after remote `putObject` of `dir.c9r` + `dirid.c9r`.
    public func createDirectory(
        parentDirId: String,
        cleartextName: String,
        skipExistsCheck: Bool = false
    ) async throws -> VaultNode {
        // Validate the raw name first: trimming would silently turn "Icon\r" into "Icon".
        try VaultName.validate(cleartextName)
        let name = cleartextName.trimmingCharacters(in: .whitespacesAndNewlines)
        try VaultName.validate(name)
        if !skipExistsCheck,
           try await list(dirId: parentDirId).contains(where: { $0.cleartextName == name }) {
            throw VaultError.alreadyExists(name)
        }

        let childDirId = UUID().uuidString
        let prepared: (encName: String, folderKeyPrefix: String, dirMarkerKey: String, dirIdKey: String, displayCipherName: String, shortened: Bool)
        prepared = try withCryptor {
            let encName = try cryptor.encryptFileName(name, dirId: Data(parentDirId.utf8)) + ".c9r"
            let parentPrefix = try DirLayout.ciphertextDirectoryPrefix(
                prefix: location.prefix,
                cryptor: cryptor,
                dirId: parentDirId
            )
            let shortened = encName.count > config.shorteningThreshold
            let displayCipherName = shortened
                ? DirLayout.shortenedName(ciphertextFileName: encName)
                : encName
            let folderKeyPrefix = parentPrefix + displayCipherName + "/"
            let dirMarkerKey = folderKeyPrefix + "dir.c9r"
            let childPrefix = try DirLayout.ciphertextDirectoryPrefix(
                prefix: location.prefix,
                cryptor: cryptor,
                dirId: childDirId
            )
            let dirIdKey = childPrefix + "dirid.c9r"
            return (encName, folderKeyPrefix, dirMarkerKey, dirIdKey, displayCipherName, shortened)
        }

        let idData = Data(childDirId.utf8)
        // dir.c9r holds the ID in plain text; the dirid.c9r backup is encrypted like a
        // regular file (header + content), as stock Cryptomator writes it.
        let backupData = try encryptSmall(idData)
        let transferToken = TransferMetrics.beginPut(
            name: name + "/",
            operation: "Create directory",
            vaultID: metricsVaultID
        )
        do {
            // dir.c9r is what makes the folder visible, so it goes last: a failed
            // create never leaves a folder without its dirid.c9r backup or, for a
            // shortened name, without the name.c9s that names it.
            try await withThrowingTaskGroup(of: Void.self) { group in
                if prepared.shortened {
                    let nameKey = prepared.folderKeyPrefix + "name.c9s"
                    let nameData = Data(prepared.encName.utf8)
                    group.addTask { try await self.store.putObject(key: nameKey, data: nameData) }
                }
                let idKey = prepared.dirIdKey
                let backup = backupData
                group.addTask { try await self.store.putObject(key: idKey, data: backup) }
                try await group.waitForAll()
            }
            try await store.putObject(key: prepared.dirMarkerKey, data: idData)
            TransferMetrics.endPutSuccess(token: transferToken, bytes: Int64(idData.count + backupData.count))
        } catch {
            TransferMetrics.endPutFailure(token: transferToken, error: error)
            throw error
        }

        return VaultNode(
            cleartextName: name,
            kind: .directory,
            cipherName: prepared.displayCipherName,
            parentDirId: parentDirId,
            dirId: childDirId,
            ciphertextKey: prepared.dirMarkerKey,
            size: nil,
            eTag: nil
        )
    }

    /// Encrypts cleartext and PUTs ciphertext remotely. Success requires remote put.
    /// Name cryptor work is brief+locked; content encrypt is parallel (GCD); PUTs concurrent.
    public func createOrOverwriteFile(
        parentDirId: String,
        cleartextName: String,
        contentsURL: URL,
        diagnosticPath: String? = nil,
        diagnosticSourceID: String? = nil,
        diagnosticRunID: UUID? = nil,
        existing: VaultNode? = nil,
        condition: PutCondition = .none
    ) async throws -> VaultNode {
        // Validate the raw name first: trimming would silently turn "Icon\r" into "Icon".
        try VaultName.validate(cleartextName)
        let name = cleartextName.trimmingCharacters(in: .whitespacesAndNewlines)
        try VaultName.validate(name)

        let clearURL = contentsURL
        let cipherURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("cryptomako-enc-\(UUID().uuidString).c9r")
        defer { try? FileManager.default.removeItem(at: cipherURL) }

        // inFlight before encrypt: Sync can encrypt for seconds with zero PUT
        // bytes; beginPut-after-encrypt made TransferMetrics look frozen/stale.
        let transferToken = TransferMetrics.beginPut(
            name: diagnosticPath ?? name,
            sourceID: diagnosticSourceID,
            runID: diagnosticRunID,
            vaultID: metricsVaultID
        )
        do {
            // Fast name/dir-id work on the shared cryptor; content encrypt on a private
            // worker so Backup Sync can encrypt many files in parallel (was the main
            // CPU serial bottleneck keeping the uplink under ~1 Mbps).
            let prepared: (encName: String, parentPrefix: String) = try withCryptor {
                let encName = try cryptor.encryptFileName(name, dirId: Data(parentDirId.utf8)) + ".c9r"
                let parentPrefix = try DirLayout.ciphertextDirectoryPrefix(
                    prefix: location.prefix,
                    cryptor: cryptor,
                    dirId: parentDirId
                )
                return (encName, parentPrefix)
            }
            // Blocking AES on a GCD queue — never on the Swift cooperative pool.
            try await encryptContentOffPool(from: clearURL, to: cipherURL)

            let ciphertextKey: String
            let displayCipherName: String
            let cipherSize = (try? cipherURL.resourceValues(forKeys: [.fileSizeKey]).fileSize).map(Int64.init) ?? 0
            var nameKey: String?
            if let existing, existing.kind == .file, existing.parentDirId == parentDirId, existing.cleartextName == name {
                // Overwrite the object that is actually stored (it may be an unpadded or
                // padded spelling written by another app), never a second copy.
                ciphertextKey = existing.ciphertextKey
                displayCipherName = existing.cipherName
            } else if prepared.encName.count > config.shorteningThreshold {
                let short = DirLayout.shortenedName(ciphertextFileName: prepared.encName)
                let folder = prepared.parentPrefix + short + "/"
                ciphertextKey = folder + "contents.c9r"
                displayCipherName = short
                nameKey = folder + "name.c9s"
            } else {
                ciphertextKey = prepared.parentPrefix + prepared.encName
                displayCipherName = prepared.encName
            }
            let eTag: String?
            do {
                eTag = try await store.putObject(key: ciphertextKey, from: cipherURL, condition: condition)
            } catch ObjectStoreError.preconditionFailed {
                throw VaultError.conflict(name)
            }
            if let nameKey {
                try await store.putObject(key: nameKey, data: Data(prepared.encName.utf8))
            }
            TransferMetrics.endPutSuccess(token: transferToken, bytes: cipherSize)
            // Local ciphertext size is authoritative; skip remote HEAD (extra RTT).
            return VaultNode(
                cleartextName: name,
                kind: .file,
                cipherName: displayCipherName,
                parentDirId: parentDirId,
                dirId: nil,
                ciphertextKey: ciphertextKey,
                size: cipherSize,
                eTag: eTag
            )
        } catch {
            TransferMetrics.endPutFailure(token: transferToken, error: error)
            throw error
        }
    }

    public func deleteFile(node: VaultNode) async throws {
        guard node.kind == .file else {
            throw VaultError.notAFile(node.cleartextName)
        }
        if node.cipherName.hasSuffix(".c9s") {
            // Contents first: if that delete fails, name.c9s must still be there, or the
            // file would vanish from listings while its ciphertext stays in the bucket.
            try await store.deleteObject(key: node.ciphertextKey)
            if let nameKey = Self.siblingKey(of: node.ciphertextKey, leaf: "contents.c9r", sibling: "name.c9s") {
                try? await store.deleteObject(key: nameKey)
            }
        } else {
            try await store.deleteObject(key: node.ciphertextKey)
        }
        // Other spellings of the same name (padded / unpadded .c9r or .c9s) would
        // otherwise reappear after the delete.
        for shadow in node.shadows where shadow.kind != .directory {
            try? await deleteFile(node: shadow)
        }
        TransferMetrics.recordDeleteSuccess(vaultID: metricsVaultID)
    }

    /// Deletes a directory marker. Refuses if the directory still has children
    /// unless `recursive` is true (Finder folder delete / trash).
    /// Sibling files delete in parallel (bounded); nested directories recurse.
    /// `onProgress` fires after each remote object removal (for Finder Progress heartbeats).
    public func deleteDirectory(
        node: VaultNode,
        recursive: Bool = false,
        onProgress: (@Sendable () -> Void)? = nil
    ) async throws {
        try await deleteDirectory(node: node, recursive: recursive, onProgress: onProgress, ancestors: [])
    }

    /// `ancestors`: directory IDs already being deleted above this one. dir.c9r is not
    /// authenticated, so a damaged or hostile bucket can point a folder at the vault
    /// root or at one of its own ancestors; a recursive delete must never follow that.
    private func deleteDirectory(
        node: VaultNode,
        recursive: Bool,
        onProgress: (@Sendable () -> Void)?,
        ancestors: Set<String>
    ) async throws {
        guard node.kind == .directory, let dirId = node.dirId else {
            throw VaultError.notADirectory(node.cleartextName)
        }
        guard !dirId.isEmpty, !ancestors.contains(dirId) else {
            throw VaultError.invalidPath("\(node.cleartextName) points at the vault root or at a folder that contains it")
        }
        let nested = ancestors.union([dirId])
        let children = try await list(dirId: dirId)
        if !children.isEmpty {
            guard recursive else {
                throw VaultError.directoryNotEmpty(node.cleartextName)
            }
            let files = children.filter { $0.kind == .file || $0.kind == .symlink }
            let dirs = children.filter { $0.kind == .directory }
            // Bound concurrency so we do not open hundreds of HTTPS deletes at once.
            try await withThrowingTaskGroup(of: Void.self) { group in
                var inFlight = 0
                var next = 0
                let limit = 8
                func scheduleFiles() {
                    while next < files.count, inFlight < limit {
                        let child = files[next]
                        next += 1
                        inFlight += 1
                        group.addTask {
                            try await self.deleteFile(node: child)
                            onProgress?()
                        }
                    }
                }
                scheduleFiles()
                while inFlight > 0 {
                    try await group.next()
                    inFlight -= 1
                    scheduleFiles()
                }
            }
            for dir in dirs {
                try await deleteDirectory(node: dir, recursive: true, onProgress: onProgress, ancestors: nested)
            }
        }
        // Parent marker + child dirid must both leave the remote store.
        if !node.ciphertextKey.isEmpty {
            try await store.deleteObject(key: node.ciphertextKey)
            if node.cipherName.hasSuffix(".c9s"),
               let nameKey = Self.siblingKey(of: node.ciphertextKey, leaf: "dir.c9r", sibling: "name.c9s") {
                try? await store.deleteObject(key: nameKey)
            }
            onProgress?()
        }
        let childPrefix = try withCryptor {
            try DirLayout.ciphertextDirectoryPrefix(
                prefix: location.prefix,
                cryptor: cryptor,
                dirId: dirId
            )
        }
        try? await store.deleteObject(key: childPrefix + "dirid.c9r")
        // Another spelling of this folder's marker: the same folder listed twice
        // goes with it; a different folder under the same name is deleted only
        // when the caller asked for a recursive delete.
        for shadow in node.shadows where shadow.kind == .directory {
            if shadow.dirId == dirId {
                try? await store.deleteObject(key: shadow.ciphertextKey)
                if shadow.cipherName.hasSuffix(".c9s"),
                   let nameKey = Self.siblingKey(of: shadow.ciphertextKey, leaf: "dir.c9r", sibling: "name.c9s") {
                    try? await store.deleteObject(key: nameKey)
                }
            } else if recursive {
                try await deleteDirectory(node: shadow, recursive: true, onProgress: onProgress, ancestors: nested)
            }
        }
        TransferMetrics.recordDeleteSuccess(vaultID: metricsVaultID)
        onProgress?()
    }

    /// The key of `sibling` in the same folder as `key`, when `key` ends in "/`leaf`".
    /// Only the last path component is replaced: a vault prefix that happens to contain
    /// "dir.c9r" or "contents.c9r" is never rewritten.
    static func siblingKey(of key: String, leaf: String, sibling: String) -> String? {
        guard key.hasSuffix("/" + leaf) else { return nil }
        return String(key.dropLast(leaf.count)) + sibling
    }

    /// Delete any vault node; directories are removed recursively (remote ciphertext only).
    public func deleteNode(
        _ node: VaultNode,
        recursive: Bool = true,
        onProgress: (@Sendable () -> Void)? = nil
    ) async throws {
        switch node.kind {
        case .directory:
            try await deleteDirectory(node: node, recursive: recursive, onProgress: onProgress)
        case .file, .symlink:
            try await deleteFile(node: node)
            onProgress?()
        }
    }

}


extension VaultSession {
    /// Ensures `/a/b/c` exists as directories; returns the dirId of the leaf.
    public func ensureDirectoryPath(_ cleartextPath: String) async throws -> String {
        let parts = cleartextPath
            .split(separator: "/")
            .map(String.init)
            .filter { !$0.isEmpty && $0 != "." }
        var parentDirId = ""
        for part in parts {
            let kids = try await list(dirId: parentDirId)
            if let existing = kids.first(where: { $0.kind == .directory && $0.cleartextName == part }),
               let id = existing.dirId
            {
                parentDirId = id
                continue
            }
            let created = try await createDirectory(parentDirId: parentDirId, cleartextName: part)
            guard let id = created.dirId else {
                throw VaultError.notADirectory(part)
            }
            parentDirId = id
        }
        return parentDirId
    }
}
