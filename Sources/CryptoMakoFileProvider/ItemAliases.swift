import CryptoMakoShared
import CryptoMakoVault
import Foundation

/// Persisted ItemAliasMap shared by every domain of this extension process (natural
/// identifiers embed random folder IDs, so vaults never collide). Lives in the app
/// group container so renamed items keep their identifiers across launches.
final class ItemAliases: @unchecked Sendable {
    static let shared = ItemAliases(url: VaultStateFiles.appGroupDirectory?.appendingPathComponent("fileprovider-item-aliases.json"))

    private let url: URL?
    private let lock = NSLock()
    private var map: ItemAliasMap

    init(url: URL?) {
        self.url = url
        if let url, let data = try? Data(contentsOf: url),
           let decoded = try? JSONDecoder().decode(ItemAliasMap.self, from: data)
        {
            map = decoded
        } else {
            map = ItemAliasMap()
        }
    }

    func emitted(for natural: String) -> String {
        lock.lock(); defer { lock.unlock() }
        let (id, changed) = map.emitted(for: natural)
        if changed { save() }
        return id
    }

    func natural(for emitted: String) -> String {
        lock.lock(); defer { lock.unlock() }
        return map.natural(for: emitted)
    }

    func recordMove(emitted: String, newNatural: String) {
        lock.lock(); defer { lock.unlock() }
        map.recordMove(emitted: emitted, newNatural: newNatural)
        save()
    }

    func remove(emitted: String) {
        lock.lock(); defer { lock.unlock() }
        map.remove(emitted: emitted)
        save()
    }

    private func save() {
        guard let url, let data = try? JSONEncoder().encode(map) else { return }
        try? data.write(to: url, options: .atomic)
    }
}
