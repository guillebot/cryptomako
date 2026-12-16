import CryptoMakoVault
import Foundation

/// createItem when the name already exists on the server (1.2.13).
///
/// macOS can ask the extension to create an item that is already in the vault,
/// for example a folder left as a pending local import after a re-import while
/// the vault was locked. Failing with "already exists" keeps the item pending
/// forever, and macOS never lists its children. Instead the existing remote
/// item is returned, so the system links the pending item to it. Nothing remote
/// is overwritten.
enum ExistingItemLink {
    /// The existing remote folder with this name, or nil when the name belongs
    /// to a file (then the caller reports the collision as before).
    static func existingDirectory(session: VaultSession, parentDirId: String, name: String) async throws -> VaultNode? {
        let wanted = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let node = try await session.list(dirId: parentDirId).first(where: { $0.cleartextName == wanted }) else {
            return nil
        }
        return node.kind == .directory ? node : nil
    }

    /// The existing remote file with this name, only when its cleartext content
    /// is byte-for-byte the same as the local contents. nil otherwise (different
    /// content, or a folder with that name): the caller keeps the conflict copy.
    static func existingFileIfSameContent(
        session: VaultSession,
        parentDirId: String,
        name: String,
        contentsURL: URL
    ) async throws -> VaultNode? {
        let wanted = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let node = try await session.list(dirId: parentDirId).first(where: { $0.cleartextName == wanted }),
              node.kind == .file
        else { return nil }
        let remote = FileManager.default.temporaryDirectory
            .appendingPathComponent("cryptomako-link-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: remote) }
        try await session.fetch(node: node, to: remote)
        guard FileManager.default.contentsEqual(atPath: remote.path, andPath: contentsURL.path) else { return nil }
        return node
    }
}

/// Whether the working set may ask macOS to re-import the domain for ledger
/// seeding. Never while the vault can't be opened (locked, failed unlock):
/// a re-import then makes macOS re-create items it already has remotely.
enum ReimportGuard {
    static func mayReimport(sessionAvailable: Bool) -> Bool { sessionAvailable }
}
