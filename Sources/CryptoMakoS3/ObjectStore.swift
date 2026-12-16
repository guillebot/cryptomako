import Foundation

/// S3-backed blob store used by the vault layer.
///
/// Product mode is **remote-only**: durable success means `putObject` / `deleteObject`
/// completed on this store (MinIO/S3). Local `DirectoryObjectStore` is for tests and
/// explicit Local mode only — never treat CloudStorage materialization as the vault.
public protocol ObjectStore: Sendable {
    func getObject(key: String) async throws -> Data
    func getObject(key: String, to fileURL: URL) async throws
    func headObject(key: String) async throws -> ListedObject
    func listImmediate(prefix: String) async throws -> PrefixListing
    func putObject(key: String, data: Data) async throws
    func putObject(key: String, from fileURL: URL) async throws
    func deleteObject(key: String) async throws
    /// Uploads only when the condition holds; returns the new ETag when the store reports one.
    /// Throws ObjectStoreError.preconditionFailed when the object changed (If-Match) or
    /// already exists (If-None-Match: *).
    func putObject(key: String, from fileURL: URL, condition: PutCondition) async throws -> String?
    /// Copies an object (server-side when the store can).
    func copyObject(from source: String, to destination: String) async throws
}

/// Conditional upload for two-device conflict detection.
public enum PutCondition: Sendable, Equatable {
    case none
    /// Upload only if the stored object still has this ETag.
    case ifMatch(String)
    /// Upload only if no object exists yet (new file).
    case ifNoneMatch
}

public enum ETag {
    /// ETags compare without quotes or a weak "W/" prefix.
    public static func normalized(_ tag: String?) -> String? {
        guard var t = tag?.trimmingCharacters(in: .whitespaces), !t.isEmpty else { return nil }
        if t.hasPrefix("W/") { t = String(t.dropFirst(2)) }
        t = t.replacingOccurrences(of: "\"", with: "")
        return t.isEmpty ? nil : t
    }
}

extension ObjectStore {
    /// Default HEAD: download the object. Real S3 stores override this.
    public func headObject(key: String) async throws -> ListedObject {
        let data = try await getObject(key: key)
        return ListedObject(key: key, size: Int64(data.count), eTag: nil)
    }

    public func putObject(key: String, from fileURL: URL) async throws {
        let data = try Data(contentsOf: fileURL)
        try await putObject(key: key, data: data)
    }

    /// Default: check the stored ETag with a HEAD right before an unconditional upload.
    /// Also the fallback for providers that reject conditional headers.
    public func putObject(key: String, from fileURL: URL, condition: PutCondition) async throws -> String? {
        try await checkByHead(key: key, condition: condition)
        try await putObject(key: key, from: fileURL)
        return ETag.normalized((try? await headObject(key: key))?.eTag)
    }

    public func checkByHead(key: String, condition: PutCondition) async throws {
        switch condition {
        case .none:
            return
        case .ifNoneMatch:
            if (try? await headObject(key: key)) != nil {
                throw ObjectStoreError.preconditionFailed(key)
            }
        case .ifMatch(let expected):
            let current: ListedObject
            do {
                current = try await headObject(key: key)
            } catch ObjectStoreError.notFound {
                throw ObjectStoreError.preconditionFailed(key)
            }
            if ETag.normalized(current.eTag) != ETag.normalized(expected) {
                throw ObjectStoreError.preconditionFailed(key)
            }
        }
    }

    /// Default copy: download and upload.
    public func copyObject(from source: String, to destination: String) async throws {
        let data = try await getObject(key: source)
        try await putObject(key: destination, data: data)
    }
}

public struct PrefixListing: Sendable {
    public var objects: [ListedObject]
    public var commonPrefixes: [String]

    public init(objects: [ListedObject] = [], commonPrefixes: [String] = []) {
        self.objects = objects
        self.commonPrefixes = commonPrefixes
    }
}

public struct ListedObject: Sendable {
    public var key: String
    public var size: Int64
    public var eTag: String?
    /// Last-Modified from the listing (nil when the store does not report it).
    public var lastModified: Date?

    public init(key: String, size: Int64, eTag: String? = nil, lastModified: Date? = nil) {
        self.key = key
        self.size = size
        self.eTag = eTag
        self.lastModified = lastModified
    }
}

public enum ObjectStoreError: Error, LocalizedError {
    case notFound(String)
    case transport(String)
    /// HTTP 412: the object changed since it was read, or exists when it shouldn't.
    case preconditionFailed(String)

    public var errorDescription: String? {
        switch self {
        case .notFound(let key):
            return "object not found: \(key)"
        case .transport(let message):
            return message
        case .preconditionFailed(let key):
            return "changed on the server since it was read: \(key)"
        }
    }
}
