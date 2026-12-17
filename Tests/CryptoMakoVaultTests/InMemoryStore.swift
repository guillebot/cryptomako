import CryptoKit
import CryptoMakoS3
import XCTest

final class InMemoryStore: ObjectStore, @unchecked Sendable {
    // createDirectory writes dir.c9r/dirid.c9r concurrently (task group); guard the dictionary.
    private let lock = NSLock()
    private var storage: [String: Data]
    var objects: [String: Data] {
        get { lock.withLock { storage } }
        set { lock.withLock { storage = newValue } }
    }

    init(objects: [String: Data]) {
        self.storage = objects
    }

    func getObject(key: String) async throws -> Data {
        guard let data = objects[key] else {
            throw ObjectStoreError.notFound(key)
        }
        return data
    }

    func getObject(key: String, to fileURL: URL) async throws {
        let data = try await getObject(key: key)
        try data.write(to: fileURL, options: .atomic)
    }

    func listImmediate(prefix: String) async throws -> PrefixListing {
        var objects: [ListedObject] = []
        var prefixes = Set<String>()
        for (key, data) in self.objects {
            guard key.hasPrefix(prefix) else { continue }
            let rest = String(key.dropFirst(prefix.count))
            if rest.isEmpty { continue }
            if let slash = rest.firstIndex(of: "/") {
                let folder = String(rest[..<slash])
                prefixes.insert(prefix + folder + "/")
            } else {
                objects.append(ListedObject(key: key, size: Int64(data.count), eTag: Self.eTag(data)))
            }
        }
        return PrefixListing(objects: objects, commonPrefixes: prefixes.sorted())
    }

    /// Content ETag like S3's (changes whenever the object is rewritten), so version
    /// checks behave as against a real bucket.
    static func eTag(_ data: Data) -> String {
        SHA256.hash(data: data).prefix(16).map { String(format: "%02x", $0) }.joined()
    }

    func headObject(key: String) async throws -> ListedObject {
        let data = try await getObject(key: key)
        return ListedObject(key: key, size: Int64(data.count), eTag: Self.eTag(data))
    }

    func putObject(key: String, data: Data) async throws {
        lock.withLock { storage[key] = data }
    }

    func deleteObject(key: String) async throws {
        guard lock.withLock({ storage.removeValue(forKey: key) }) != nil else {
            throw ObjectStoreError.notFound(key)
        }
    }
}
