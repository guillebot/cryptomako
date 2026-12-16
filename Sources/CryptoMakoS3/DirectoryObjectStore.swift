import Foundation

/// Filesystem-backed `ObjectStore`. Used for `cryptomako --local`, unit tests,
/// and explicit Local mode only. Product File Provider mounts are remote-only (S3).
public final class DirectoryObjectStore: ObjectStore, @unchecked Sendable {
    public let root: URL

    public init(root: URL) {
        self.root = root
    }

    public func getObject(key: String) async throws -> Data {
        let url = try SafePath.resolve(root: root, key: key)
        guard FileManager.default.fileExists(atPath: url.path) else {
            throw ObjectStoreError.notFound(key)
        }
        return try Data(contentsOf: url)
    }

    public func getObject(key: String, to fileURL: URL) async throws {
        let source = try SafePath.resolve(root: root, key: key)
        guard FileManager.default.fileExists(atPath: source.path) else {
            throw ObjectStoreError.notFound(key)
        }
        if FileManager.default.fileExists(atPath: fileURL.path) {
            try FileManager.default.removeItem(at: fileURL)
        }
        try FileManager.default.copyItem(at: source, to: fileURL)
    }

    public func headObject(key: String) async throws -> ListedObject {
        let url = try SafePath.resolve(root: root, key: key)
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir), !isDir.boolValue else {
            throw ObjectStoreError.notFound(key)
        }
        let values = try url.resourceValues(forKeys: [.fileSizeKey, .contentModificationDateKey])
        let size = Int64(values.fileSize ?? 0)
        return ListedObject(key: key, size: size, eTag: Self.eTag(size: size, modified: values.contentModificationDate), lastModified: values.contentModificationDate)
    }

    public func listImmediate(prefix: String) async throws -> PrefixListing {
        let dir = try SafePath.resolve(root: root, key: prefix)
        var objects: [ListedObject] = []
        var prefixes: [String] = []
        let items = (try? FileManager.default.contentsOfDirectory(
            at: dir,
            includingPropertiesForKeys: [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey]
        )) ?? []
        for item in items {
            let isDir = (try? item.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) ?? false
            if isDir {
                prefixes.append(prefix + item.lastPathComponent + "/")
            } else {
                let size = (try? item.resourceValues(forKeys: [.fileSizeKey]).fileSize).map(Int64.init) ?? 0
                let modified = try? item.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate
                objects.append(ListedObject(key: prefix + item.lastPathComponent, size: size, eTag: Self.eTag(size: size, modified: modified), lastModified: modified))
            }
        }
        return PrefixListing(objects: objects, commonPrefixes: prefixes)
    }

    public func putObject(key: String, data: Data) async throws {
        let url = try SafePath.resolve(root: root, key: key)
        try FileManager.default.createDirectory(
            at: url.deletingLastPathComponent(),
            withIntermediateDirectories: true
        )
        try data.write(to: url, options: .atomic)
    }

    /// Local stand-in for an S3 ETag: changes whenever the file is rewritten.
    static func eTag(size: Int64, modified: Date?) -> String {
        let micros = Int64(((modified ?? .distantPast).timeIntervalSince1970 * 1_000_000).rounded())
        return "local-\(size)-\(micros)"
    }

    private let writeLock = NSLock()

    public func putObject(key: String, from fileURL: URL, condition: PutCondition) async throws -> String? {
        let data = try Data(contentsOf: fileURL)
        let url = try SafePath.resolve(root: root, key: key)
        // Check and write under one lock so two local writers can't both pass the check.
        try writeLock.withLock {
            let fm = FileManager.default
            let exists = fm.fileExists(atPath: url.path)
            switch condition {
            case .none:
                break
            case .ifNoneMatch:
                if exists { throw ObjectStoreError.preconditionFailed(key) }
            case .ifMatch(let expected):
                guard exists else { throw ObjectStoreError.preconditionFailed(key) }
                let v = try url.resourceValues(forKeys: [.fileSizeKey, .contentModificationDateKey])
                let current = Self.eTag(size: Int64(v.fileSize ?? 0), modified: v.contentModificationDate)
                if current != ETag.normalized(expected) { throw ObjectStoreError.preconditionFailed(key) }
            }
            try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: url, options: .atomic)
        }
        return try await headObject(key: key).eTag
    }

    public func copyObject(from source: String, to destination: String) async throws {
        let src = try SafePath.resolve(root: root, key: source)
        let dst = try SafePath.resolve(root: root, key: destination)
        guard FileManager.default.fileExists(atPath: src.path) else { throw ObjectStoreError.notFound(source) }
        try FileManager.default.createDirectory(at: dst.deletingLastPathComponent(), withIntermediateDirectories: true)
        if FileManager.default.fileExists(atPath: dst.path) { try FileManager.default.removeItem(at: dst) }
        try FileManager.default.copyItem(at: src, to: dst)
    }

    public func deleteObject(key: String) async throws {
        let url = try SafePath.resolve(root: root, key: key)
        guard FileManager.default.fileExists(atPath: url.path) else {
            throw ObjectStoreError.notFound(key)
        }
        try FileManager.default.removeItem(at: url)
    }
}
