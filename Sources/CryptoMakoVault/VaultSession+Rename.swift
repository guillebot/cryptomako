import CryptomatorCryptoLib
import CryptoMakoS3
import CryptoMakoShared
import Foundation

extension VaultSession {
    /// Folder at the vault root that "Move to Trash" uses instead of deleting from the bucket.
    public static let trashFolderName = "CryptoMako Trash"

    struct TargetLocation {
        var encName: String
        /// Folder of the entry: "<parent>/<encName>/" or "<parent>/<hash>.c9s/".
        var folder: String
        /// Flat key for a regular file with a short name.
        var flatFileKey: String
        var display: String
        var shortened: Bool

        var fileKey: String { shortened ? folder + "contents.c9r" : flatFileKey }
        var dirKey: String { folder + "dir.c9r" }
        var symlinkKey: String { folder + "symlink.c9r" }
        var nameKey: String? { shortened ? folder + "name.c9s" : nil }
    }

    func targetLocation(name: String, parentDirId: String) throws -> TargetLocation {
        try withCryptor {
            let encName = try cryptor.encryptFileName(name, dirId: Data(parentDirId.utf8)) + ".c9r"
            let parentPrefix = try DirLayout.ciphertextDirectoryPrefix(prefix: location.prefix, cryptor: cryptor, dirId: parentDirId)
            let shortened = encName.count > config.shorteningThreshold
            let display = shortened ? DirLayout.shortenedName(ciphertextFileName: encName) : encName
            return TargetLocation(
                encName: encName,
                folder: parentPrefix + display + "/",
                flatFileKey: parentPrefix + encName,
                display: display,
                shortened: shortened
            )
        }
    }

    /// Renames and/or moves a file or folder without touching its contents.
    ///
    /// Content encryption isn't bound to the name, so a file's ciphertext is copied
    /// as-is to its new encrypted name (server-side when possible) and the old object
    /// is deleted. A folder moves by writing its dir.c9r (same folder ID) under the new
    /// name; its contents stay where they are. Long names get a padded .c9s folder,
    /// so renaming an old unpadded .c9s entry rewrites it padded.
    public func rename(
        _ node: VaultNode,
        toParentDirId newParent: String,
        newName rawName: String,
        replaceExisting: Bool = false
    ) async throws -> VaultNode {
        try VaultName.validate(rawName)
        let name = rawName.trimmingCharacters(in: .whitespacesAndNewlines)
        try VaultName.validate(name)
        if node.parentDirId == newParent && node.cleartextName == name { return node }
        if node.kind == .directory, let id = node.dirId, id == newParent || id.isEmpty {
            throw VaultError.invalidPath(name)
        }
        let siblings = try await list(dirId: newParent)
        var replaced: VaultNode?
        if let existing = siblings.first(where: { $0.cleartextName == name }),
           existing.ciphertextKey != node.ciphertextKey
        {
            guard replaceExisting, existing.kind != .directory, node.kind != .directory else {
                throw VaultError.alreadyExists(name)
            }
            replaced = existing
        }
        let target = try targetLocation(name: name, parentDirId: newParent)
        var moved = node
        moved.cleartextName = name
        moved.parentDirId = newParent
        moved.shadows = []

        switch node.kind {
        case .file, .symlink:
            let destKey: String
            if let replaced, replaced.kind == node.kind {
                destKey = replaced.ciphertextKey
                moved.cipherName = replaced.cipherName
            } else {
                if let replaced { try await deleteFile(node: replaced) }
                destKey = node.kind == .file ? target.fileKey : target.symlinkKey
                moved.cipherName = target.display
            }
            try await store.copyObject(from: node.ciphertextKey, to: destKey)
            if destKey != replaced?.ciphertextKey, let nameKey = target.nameKey {
                try await store.putObject(key: nameKey, data: Data(target.encName.utf8))
            }
            for shadow in replaced?.shadows ?? [] where shadow.kind != .directory {
                try? await deleteFile(node: shadow)
            }
            moved.ciphertextKey = destKey
            if let meta = try? await store.headObject(key: destKey) {
                moved.eTag = meta.eTag
                moved.size = meta.size
            }
            try await deleteOldEntry(node, keepingKey: destKey)
            for shadow in node.shadows where shadow.kind == node.kind {
                try? await deleteOldEntry(shadow, keepingKey: destKey)
            }
        case .directory:
            guard let dirId = node.dirId else { throw VaultError.notADirectory(node.cleartextName) }
            try await store.putObject(key: target.dirKey, data: Data(dirId.utf8))
            if let nameKey = target.nameKey {
                try await store.putObject(key: nameKey, data: Data(target.encName.utf8))
            }
            moved.cipherName = target.display
            moved.ciphertextKey = target.dirKey
            try await deleteOldEntry(node, keepingKey: target.dirKey)
            // The same folder under its other spelling moves along; a different
            // folder hidden under the same name stays where it was.
            for shadow in node.shadows where shadow.kind == .directory && shadow.dirId == dirId {
                try? await deleteOldEntry(shadow, keepingKey: target.dirKey)
            }
        }
        return moved
    }

    /// Deletes the objects of an entry's old name (not a folder's contents).
    private func deleteOldEntry(_ node: VaultNode, keepingKey: String) async throws {
        guard node.ciphertextKey != keepingKey else { return }
        try await store.deleteObject(key: node.ciphertextKey)
        if node.cipherName.hasSuffix(".c9s") {
            let folder = String(node.ciphertextKey[..<(node.ciphertextKey.lastIndex(of: "/").map { node.ciphertextKey.index(after: $0) } ?? node.ciphertextKey.startIndex)])
            try? await store.deleteObject(key: folder + "name.c9s")
        }
    }

    /// Saves our version of a file that lost a conflict next to the server's copy, as
    /// "name (Conflict from <device> YYYY-MM-DD HHmm).ext" (local time).
    public func saveConflictCopy(
        parentDirId: String,
        originalName: String,
        contentsURL: URL,
        device: String = DeviceName.current,
        date: Date = Date()
    ) async throws -> VaultNode {
        for counter in 1...20 {
            let name = ConflictName.make(originalName, device: device, date: date, counter: counter)
            do {
                return try await createOrOverwriteFile(
                    parentDirId: parentDirId,
                    cleartextName: name,
                    contentsURL: contentsURL,
                    condition: .ifNoneMatch
                )
            } catch VaultError.conflict {
                continue
            }
        }
        throw VaultError.alreadyExists(originalName)
    }

    /// "Move to Trash": moves the item into the "CryptoMako Trash" folder at the vault
    /// root instead of deleting it from the bucket. Deleting from there is permanent.
    public func moveToVaultTrash(_ node: VaultNode) async throws -> VaultNode {
        let trashId: String
        if let id = try await existingDirectoryId(parentDirId: "", cleartextName: Self.trashFolderName) {
            trashId = id
        } else {
            let created = try await createDirectory(parentDirId: "", cleartextName: Self.trashFolderName)
            guard let id = created.dirId else { throw VaultError.notADirectory(Self.trashFolderName) }
            trashId = id
        }
        // Already in the trash (or the trash itself): leave it; nothing is deleted.
        if node.parentDirId == trashId || node.dirId == trashId { return node }
        let taken = Set(try await list(dirId: trashId).map(\.cleartextName))
        var name = node.cleartextName
        var n = 2
        while taken.contains(name) {
            name = ConflictName.numbered(node.cleartextName, n)
            n += 1
        }
        return try await rename(node, toParentDirId: trashId, newName: name)
    }

    // MARK: - dirid.c9r

    /// Encrypts a small payload as a regular vault file (header + content chunks).
    func encryptSmall(_ data: Data) throws -> Data {
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("cryptomako-small-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }
        let clear = tmp.appendingPathComponent("clear")
        let cipher = tmp.appendingPathComponent("cipher")
        try data.write(to: clear)
        try withCryptor { try cryptor.encryptContentChecked(from: clear, to: cipher) }
        return try Data(contentsOf: cipher)
    }

    func decryptSmall(_ data: Data) throws -> Data {
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("cryptomako-small-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }
        let cipher = tmp.appendingPathComponent("cipher")
        let clear = tmp.appendingPathComponent("clear")
        try data.write(to: cipher)
        try withCryptor { try cryptor.decryptContentChecked(from: cipher, to: clear) }
        return try Data(contentsOf: clear)
    }

    /// Reads a dirid.c9r backup (recovery only; listings ignore the file). Accepts the
    /// encrypted form stock Cryptomator writes (and CryptoMako from 1.2.8), the plain-text
    /// ID CryptoMako wrote before, and an empty file (root). nil when it is neither.
    public func readDirIdBackup(_ data: Data) -> String? {
        if data.isEmpty { return "" }
        if data.count >= 68, let clear = try? decryptSmall(data),
           let id = String(data: clear, encoding: .ascii), id.count <= 36
        {
            return id
        }
        if data.count <= 36, let id = String(data: data, encoding: .ascii),
           id.allSatisfy({ $0.isLetter || $0.isNumber || $0 == "-" })
        {
            return id
        }
        return nil
    }
}
