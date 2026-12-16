import Foundation

/// File Provider item identifiers are derived from where an item lives (files:
/// parent folder + encrypted name; folders: parent + folder ID), but the system
/// needs an item to keep its identifier when it is renamed or moved. This map keeps
/// the identifier the system knows ("emitted") for an item whose natural identifier
/// changed, and resolves it back.
///
/// Folders are keyed by folder ID, so every spelling of a moved folder's identifier
/// (and every child's parent reference) maps to the one the system knows.
public struct ItemAliasMap: Codable, Equatable, Sendable {
    /// emitted → current natural identifier.
    public private(set) var forward: [String: String] = [:]
    /// key of the current natural identifier → emitted.
    public private(set) var reverse: [String: String] = [:]

    public init() {}

    public var isEmpty: Bool { forward.isEmpty }

    static func key(_ natural: String) -> String {
        if case .directory(let dirId, _)? = ItemIdentifier(rawValue: natural) { return "dir:" + dirId }
        return natural
    }

    /// Identifier to hand the system for an item whose natural identifier is natural.
    /// Mints a fresh alias when the natural identifier is already taken by another
    /// (renamed) item, e.g. a new "a.txt" after "a.txt" was renamed to "b.txt".
    public mutating func emitted(for natural: String, mint: () -> String = { "a:" + UUID().uuidString }) -> (id: String, changed: Bool) {
        if let known = reverse[Self.key(natural)] { return (known, false) }
        if let owner = forward[natural], owner != natural {
            let fresh = mint()
            forward[fresh] = natural
            reverse[Self.key(natural)] = fresh
            return (fresh, true)
        }
        return (natural, false)
    }

    /// Natural identifier for an identifier the system passed in.
    public func natural(for emitted: String) -> String { forward[emitted] ?? emitted }

    /// The item the system knows as emitted now lives at newNatural.
    public mutating func recordMove(emitted: String, newNatural: String) {
        let old = forward[emitted] ?? emitted
        if old == newNatural { return }
        if reverse[Self.key(old)] == emitted { reverse[Self.key(old)] = nil }
        if newNatural == emitted {
            forward[emitted] = nil
        } else {
            forward[emitted] = newNatural
            reverse[Self.key(newNatural)] = emitted
        }
    }

    /// The item the system knows as emitted is gone.
    public mutating func remove(emitted: String) {
        guard let natural = forward.removeValue(forKey: emitted) else { return }
        if reverse[Self.key(natural)] == emitted { reverse[Self.key(natural)] = nil }
    }
}
