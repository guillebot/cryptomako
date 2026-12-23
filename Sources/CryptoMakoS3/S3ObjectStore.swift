import CryptoKit
import CryptoMakoLogging
import Foundation
import Darwin
import OSLog
import os

public struct S3Settings: Sendable {
    public var endpoint: URL
    public var region: String
    public var bucket: String
    public var accessKey: String
    public var secretKey: String
    public var pathStyle: Bool

    public init(
        endpoint: URL,
        region: String,
        bucket: String,
        accessKey: String,
        secretKey: String,
        pathStyle: Bool = true
    ) {
        self.endpoint = endpoint
        self.region = region
        self.bucket = bucket
        self.accessKey = accessKey
        self.secretKey = secretKey
        self.pathStyle = pathStyle
    }
}

/// S3 client built on `URLSession` + hand-rolled SigV4.
///
/// Deliberately free of SwiftNIO: a File Provider extension is memory-capped and
/// cannot afford an event-loop group, and `fetchContents` wants downloads written
/// straight to a file URL.
public final class S3ObjectStore: ObjectStore {
    private let settings: S3Settings
    /// Pool of URLSessions. CFNetwork HTTP/2 multiplexes an entire session onto
    /// one TCP connection per host; Zscaler-style middleboxes often rate-limit
    /// that single flow to ~1 Mbps. Separate sessions → separate TCP connections
    /// so Backup Sync concurrency can actually fill the uplink.
    private let sessions: [URLSession]
    private let sessionPick = OSAllocatedUnfairLock(initialState: 0)

    /// - Parameter configureSession: Optional mutator for each pooled
    ///   `URLSessionConfiguration` (e.g. apply app-group proxy preferences).
    ///   Invoked before the session is created; not used when `session` is injected.
    /// - Parameter session: In DEBUG builds only, an injected session may use plain
    ///   HTTP for unit tests. Release builds always require `https` and reject URL
    ///   userinfo.
    public init(
        settings: S3Settings,
        session: URLSession? = nil,
        configureSession: ((URLSessionConfiguration) -> Void)? = nil
    ) throws {
        #if DEBUG
        let allowPlainHTTP = session != nil
        #else
        let allowPlainHTTP = false
        #endif
        try Self.validateEndpoint(settings.endpoint, allowPlainHTTP: allowPlainHTTP)
        self.settings = settings
        if let session {
            self.sessions = [session]
        } else {
            // MinIO GETs must never hit URLCache: a stale masterkey.cryptomator
            // from before a vault rewrite makes unlock fail while boto/fresh
            // sessions succeed.
            func makeConfig() -> URLSessionConfiguration {
                let config = URLSessionConfiguration.ephemeral
                config.requestCachePolicy = .reloadIgnoringLocalCacheData
                config.urlCache = nil
                // Per-session cap; pool size multiplies total connections under HTTP/2.
                config.httpMaximumConnectionsPerHost = 8
                config.httpShouldUsePipelining = true
                config.timeoutIntervalForRequest = 600
                config.timeoutIntervalForResource = 86_400
                configureSession?(config)
                return config
            }
            // 16 sessions × 8 conn/host ≈ plenty of parallel TCP flows through a
            // middlebox that throttles per connection.
            self.sessions = (0..<16).map { _ in URLSession(configuration: makeConfig()) }
        }
    }

    private func nextSession() -> URLSession {
        let index = sessionPick.withLock { state -> Int in
            let current = state
            state &+= 1
            return current
        }
        return sessions[index % sessions.count]
    }

    /// Production traffic is HTTPS only. Plain HTTP exists solely so tests can
    /// inject a `URLProtocol` session; credentials in the URL are never accepted.
    private static func validateEndpoint(_ endpoint: URL, allowPlainHTTP: Bool) throws {
        if endpoint.user != nil || endpoint.password != nil {
            throw ObjectStoreError.transport("S3 endpoint must not include userinfo")
        }
        switch endpoint.scheme?.lowercased() {
        case "https":
            return
        case "http" where allowPlainHTTP:
            return
        default:
            throw ObjectStoreError.transport("S3 endpoint must use https://")
        }
    }

    /// Kept for symmetry with the previous NIO-backed client; `URLSession` needs no teardown.
    public func shutdown() async throws {}

    public func getObject(key: String) async throws -> Data {
        let request = try signedRequest(method: "GET", key: key, query: [])
        let (data, response) = try await send(request, key: key)
        try check(response, key: key, body: data, method: "GET")
        return data
    }

    public func headObject(key: String) async throws -> ListedObject {
        let request = try signedRequest(method: "HEAD", key: key, query: [])
        let (_, response) = try await send(request, key: key)
        try check(response, key: key, body: nil, method: "HEAD")
        guard let http = response as? HTTPURLResponse else {
            throw ObjectStoreError.transport("HEAD returned a non-HTTP response")
        }
        let length = http.value(forHTTPHeaderField: "Content-Length").flatMap(Int64.init) ?? 0
        let eTag = http.value(forHTTPHeaderField: "ETag")?
            .replacingOccurrences(of: "\"", with: "")
        return ListedObject(key: key, size: length, eTag: eTag)
    }

    public func getObject(key: String, to fileURL: URL) async throws {
        let request = try signedRequest(method: "GET", key: key, query: [])
        let (tempURL, response): (URL, URLResponse)
        do {
            (tempURL, response) = try await nextSession().download(for: request)
        } catch {
            throw ObjectStoreError.transport(describe(error))
        }
        let errorBody: Data?
        if let http = response as? HTTPURLResponse, !(200...299).contains(http.statusCode),
           let handle = try? FileHandle(forReadingFrom: tempURL) {
            defer { try? handle.close() }
            errorBody = try? handle.read(upToCount: 4096)
        } else {
            errorBody = nil
        }
        do {
            try check(response, key: key, body: errorBody, method: "GET")
        } catch {
            try? FileManager.default.removeItem(at: tempURL)
            throw error
        }
        if FileManager.default.fileExists(atPath: fileURL.path) {
            try FileManager.default.removeItem(at: fileURL)
        }
        try FileManager.default.moveItem(at: tempURL, to: fileURL)
    }

    public func listImmediate(prefix: String) async throws -> PrefixListing {
        var objects: [ListedObject] = []
        var prefixes: [String] = []
        var token: String?
        var seenTokens = Set<String>()

        repeat {
            var query = [
                URLQueryItem(name: "list-type", value: "2"),
                URLQueryItem(name: "delimiter", value: "/"),
                URLQueryItem(name: "max-keys", value: "1000"),
                URLQueryItem(name: "prefix", value: prefix),
            ]
            if let token {
                query.append(URLQueryItem(name: "continuation-token", value: token))
            }
            let request = try signedRequest(method: "GET", key: "", query: query)
            let (data, response) = try await send(request, key: prefix)
            try check(response, key: prefix, body: data, method: "GET")

            let result = try ListObjectsParser.parse(data)
            objects.append(contentsOf: result.listing.objects)
            prefixes.append(contentsOf: result.listing.commonPrefixes)
            token = try Self.nextListToken(result, prefix: prefix, seen: &seenTokens)
        } while token != nil

        return PrefixListing(objects: objects, commonPrefixes: prefixes)
    }


    /// Fail closed on a listing that cannot be completed: a truncated page without a
    /// continuation token, or a token the server already sent (which would loop
    /// forever). A silently partial listing would make items vanish from Finder.
    static func nextListToken(_ result: ListObjectsParser.Result, prefix: String, seen: inout Set<String>) throws -> String? {
        guard result.isTruncated else { return nil }
        guard let next = result.nextContinuationToken, !next.isEmpty else {
            throw ObjectStoreError.transport("S3 listing of \(prefix) is truncated but has no continuation token")
        }
        guard seen.insert(next).inserted else {
            throw ObjectStoreError.transport("S3 listing of \(prefix) repeated a continuation token")
        }
        return next
    }

    private static let putLog = CMLog(category: "s3-put")
    /// Attempts for a single PUT (1 initial + retries). Transient WireGuard/MinIO drops
    /// (-1005 mid-body) are common; fail-closed only after these are exhausted.
    private static let maxPutAttempts = 5

    /// URLError / POSIX codes that often clear after a fresh TCP connection.
    private func isTransientTransportError(_ error: Error) -> Bool {
        var current: Error? = error
        var depth = 0
        while let err = current, depth < 6 {
            let ns = err as NSError
            if ns.domain == NSURLErrorDomain {
                switch ns.code {
                case NSURLErrorNetworkConnectionLost, // -1005
                     NSURLErrorTimedOut, // -1001
                     NSURLErrorNotConnectedToInternet: // -1009
                    return true
                default:
                    break
                }
            }
            if ns.domain == NSPOSIXErrorDomain {
                // ECONNABORTED=53, ECONNRESET=54 on Darwin
                if ns.code == Int(ECONNABORTED) || ns.code == Int(ECONNRESET) {
                    return true
                }
            }
            current = ns.userInfo[NSUnderlyingErrorKey] as? Error
            depth += 1
        }
        return false
    }

    private func putBackoffNanoseconds(attempt: Int) -> UInt64 {
        // attempt 1 failed → wait ~0.4s, then ~0.8s, ~1.6s, ~3.2s (+ jitter)
        let baseMs = 400.0 * pow(2.0, Double(max(0, attempt - 1)))
        let capped = min(baseMs, 5_000.0)
        let jitter = Double.random(in: 0..<0.25) * capped
        return UInt64((capped + jitter) * 1_000_000.0)
    }

    /// Retries only raw URLSession transport failures. HTTP 403/4xx/5xx from `check`
    /// are not retried (auth/config stay fail-closed).
    private func withTransientPutRetry(
        key: String,
        operation: () async throws -> Void
    ) async throws {
        var attempt = 0
        var lastError: Error?
        while attempt < Self.maxPutAttempts {
            attempt += 1
            do {
                try await operation()
                if attempt > 1 {
                    Self.putLog.info?.info("S3 PUT succeeded after retry key=\(key, privacy: .private(mask: .hash)) attempts=\(attempt)")
                }
                return
            } catch is CancellationError {
                throw CancellationError()
            } catch let store as ObjectStoreError {
                // HTTP status mapping from `check` — do not retry or re-wrap.
                throw store
            } catch {
                lastError = error
                let ns = error as NSError
                if ns.domain == NSURLErrorDomain && ns.code == NSURLErrorCancelled {
                    throw CancellationError()
                }
                let transient = isTransientTransportError(error)
                let willRetry = transient && attempt < Self.maxPutAttempts
                if willRetry {
                    let delay = putBackoffNanoseconds(attempt: attempt)
                    Self.putLog.warning?.warning(
                        "S3 PUT transient failure key=\(key, privacy: .private(mask: .hash)) attempt=\(attempt)/\(Self.maxPutAttempts) error=\(self.describe(error), privacy: .private(mask: .hash)) backoffMs=\(delay / 1_000_000)"
                    )
                    try await Task.sleep(nanoseconds: delay)
                    continue
                }
                throw ObjectStoreError.transport(describe(error))
            }
        }
        throw ObjectStoreError.transport(describe(lastError ?? ObjectStoreError.transport("PUT retry exhausted")))
    }

    public func putObject(key: String, data: Data) async throws {
        // Hash the body so MinIO/S3 accept the SigV4 signature. Success means
        // the remote object exists — never treat a local CloudStorage write as done.
        let digest = SHA256.hash(data: data)
        let payloadHash = digest.map { String(format: "%02x", $0) }.joined()
        try await withTransientPutRetry(key: key) {
            var request = try self.signedRequest(method: "PUT", key: key, query: [], payloadHash: payloadHash)
            request.httpBody = data
            request.setValue(String(data.count), forHTTPHeaderField: "Content-Length")
            // Fresh session pick per attempt (pooled URLSessions → new TCP flow).
            let (body, response): (Data, URLResponse)
            do {
                (body, response) = try await self.nextSession().data(for: request)
            } catch {
                // Re-throw raw URLError so retry helper can classify transient codes.
                throw error
            }
            try self.check(response, key: key, body: body, method: "PUT")
        }
        // PUT HTTP 2xx is durable success. The follow-up HEAD doubled RTT per object
        // and starved Backup Sync on latency-bound uplinks (small-file death << 1 Mbps).
    }

    /// Stream ciphertext from disk with UNSIGNED-PAYLOAD (no full-file RAM + SHA256).
    /// Overrides the protocol default that `Data(contentsOf:)` + hashed put — that path
    /// was a primary Backup Sync throughput / memory bottleneck.
    public func putObject(key: String, from fileURL: URL) async throws {
        let size = (try? fileURL.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
        try await withTransientPutRetry(key: key) {
            var request = try self.signedRequest(
                method: "PUT",
                key: key,
                query: [],
                payloadHash: "UNSIGNED-PAYLOAD"
            )
            request.setValue(String(size), forHTTPHeaderField: "Content-Length")
            let response: URLResponse
            do {
                (_, response) = try await self.nextSession().upload(for: request, fromFile: fileURL)
            } catch {
                throw error
            }
            try self.check(response, key: key, body: nil, method: "PUT")
        }
    }

    /// True once the provider rejected If-Match / If-None-Match: from then on the
    /// stored ETag is checked with a HEAD right before each upload.
    private let conditionalUnsupported = OSAllocatedUnfairLock(initialState: false)

    public func putObject(key: String, from fileURL: URL, condition: PutCondition) async throws -> String? {
        if condition == .none || conditionalUnsupported.withLock({ $0 }) {
            try await checkByHead(key: key, condition: condition)
            return try await putFile(key: key, fileURL: fileURL, headers: [:])
        }
        var headers: [String: String] = [:]
        switch condition {
        case .ifMatch(let tag):
            headers["If-Match"] = "\"\(ETag.normalized(tag) ?? tag)\""
        case .ifNoneMatch:
            headers["If-None-Match"] = "*"
        case .none:
            break
        }
        do {
            return try await putFile(key: key, fileURL: fileURL, headers: headers)
        } catch ObjectStoreError.transport(let message) where Self.rejectsConditionalHeaders(message) {
            conditionalUnsupported.withLock { $0 = true }
            Self.putLog.info?.notice("S3 provider rejects conditional uploads; checking the ETag with HEAD before each upload instead")
            try await checkByHead(key: key, condition: condition)
            return try await putFile(key: key, fileURL: fileURL, headers: [:])
        }
    }

    static func rejectsConditionalHeaders(_ message: String) -> Bool {
        if message.contains("HTTP 501") || message.contains("NotImplemented") { return true }
        guard message.contains("HTTP 400") else { return false }
        let lower = message.lowercased()
        return lower.contains("if-match") || lower.contains("if-none-match") || lower.contains("conditional")
    }

    private func putFile(key: String, fileURL: URL, headers: [String: String]) async throws -> String? {
        let size = (try? fileURL.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
        var eTag: String?
        try await withTransientPutRetry(key: key) {
            var request = try self.signedRequest(method: "PUT", key: key, query: [], payloadHash: "UNSIGNED-PAYLOAD")
            request.setValue(String(size), forHTTPHeaderField: "Content-Length")
            for (name, value) in headers {
                request.setValue(value, forHTTPHeaderField: name)
            }
            let (body, response) = try await self.nextSession().upload(for: request, fromFile: fileURL)
            try self.check(response, key: key, body: body, method: "PUT")
            eTag = ETag.normalized((response as? HTTPURLResponse)?.value(forHTTPHeaderField: "ETag"))
        }
        return eTag
    }

    /// Server-side copy (x-amz-copy-source); falls back to download + upload when the
    /// provider refuses it.
    public func copyObject(from source: String, to destination: String) async throws {
        let copySource = "/" + settings.bucket + "/" + Self.encodeCopySource(source)
        do {
            var request = try signedRequest(
                method: "PUT",
                key: destination,
                query: [],
                extraSignedHeaders: ["x-amz-copy-source": copySource]
            )
            request.setValue("0", forHTTPHeaderField: "Content-Length")
            let (body, response) = try await send(request, key: destination)
            try check(response, key: destination, body: body, method: "PUT")
            // CopyObject can answer 200 with an <Error> body.
            if String(decoding: body.prefix(1024), as: UTF8.self).contains("<Error>") {
                throw ObjectStoreError.transport("server-side copy failed for \(destination)\(Self.errorDetail(body))")
            }
        } catch ObjectStoreError.notFound(let key) {
            throw ObjectStoreError.notFound(key)
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            Self.putLog.info?.notice("server-side copy unavailable (\(error.localizedDescription, privacy: .private(mask: .hash))); copying through the app")
            let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("cryptomako-copy-\(UUID().uuidString).c9r")
            defer { try? FileManager.default.removeItem(at: tmp) }
            try await getObject(key: source, to: tmp)
            try await putObject(key: destination, from: tmp)
        }
    }

    static func encodeCopySource(_ key: String) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "-._~/")
        return key.addingPercentEncoding(withAllowedCharacters: allowed) ?? key
    }

    public func deleteObject(key: String) async throws {
        let request = try signedRequest(method: "DELETE", key: key, query: [])
        let (body, response) = try await send(request, key: key)
        try check(response, key: key, body: body, method: "DELETE")
    }

    // MARK: - Request building

    private func signedRequest(method: String, key: String, query: [URLQueryItem], payloadHash: String = SigV4.emptyPayloadSHA256, extraSignedHeaders: [String: String] = [:]) throws -> URLRequest {
        guard var components = URLComponents(url: settings.endpoint, resolvingAgainstBaseURL: false) else {
            throw ObjectStoreError.transport("bad endpoint")
        }
        if settings.pathStyle {
            components.path = "/" + settings.bucket + (key.isEmpty ? "/" : "/" + key)
        } else {
            guard let host = components.host else {
                throw ObjectStoreError.transport("bad endpoint host")
            }
            components.host = settings.bucket + "." + host
            components.path = key.isEmpty ? "/" : "/" + key
        }
        components.percentEncodedQuery = query.isEmpty
            ? nil
            : SigV4.canonicalQueryString(items: query)

        guard let url = components.url else {
            throw ObjectStoreError.transport("bad request URL")
        }
        var request = URLRequest(url: url)
        request.httpMethod = method
        let headers = SigV4.sign(
            request: request,
            credentials: SigV4.Credentials(
                accessKey: settings.accessKey,
                secretKey: settings.secretKey,
                region: settings.region
            ),
            payloadHash: payloadHash,
            extraHeaders: extraSignedHeaders
        )
        for (name, value) in headers {
            request.setValue(value, forHTTPHeaderField: name)
        }
        return request
    }

    private func send(_ request: URLRequest, key: String) async throws -> (Data, URLResponse) {
        do {
            return try await nextSession().data(for: request)
        } catch {
            throw ObjectStoreError.transport(describe(error))
        }
    }

    /// Messages keep "access denied" / "HTTP 403" (Backup Sync and TransferMetrics classify on
    /// them) and carry the method plus the parsed S3 Code/Message instead of raw XML, so
    /// S3ErrorExplainer can turn them into plain language.
    private func check(_ response: URLResponse, key: String, body: Data?, method: String) throws {
        // Fail closed: a response that is not HTTP carries no status to trust.
        guard let http = response as? HTTPURLResponse else {
            throw ObjectStoreError.transport("non-HTTP response for \(key) (\(method))")
        }
        switch http.statusCode {
        case 200...299:
            return
        case 404:
            // A missing bucket or a non-S3 reverse-proxy/web-server 404 is a
            // configuration error, not a missing object.
            let parsed = body.flatMap(S3ErrorBody.parse)
            if parsed?.code == "NoSuchBucket" {
                throw ObjectStoreError.transport("HTTP 404 for \(key) (\(method))\(Self.errorDetail(body))")
            }
            if Self.isNonS3NotFound(response: http, body: body, parsedError: parsed) {
                throw ObjectStoreError.transport("HTTP 404 for \(key) (\(method))\(Self.nonS3Detail(response: http, body: body))")
            }
            throw ObjectStoreError.notFound(key)
        case 412:
            throw ObjectStoreError.preconditionFailed(key)
        case 409 where body.flatMap(S3ErrorBody.parse)?.code == "ConditionalRequestConflict":
            throw ObjectStoreError.preconditionFailed(key)
        case 403:
            throw ObjectStoreError.transport("access denied for \(key) (HTTP 403, \(method))\(Self.errorDetail(body))")
        default:
            throw ObjectStoreError.transport("HTTP \(http.statusCode) for \(key) (\(method))\(Self.errorDetail(body))")
        }
    }

    /// " Code: Message" from an S3 error body, else a short single-line excerpt.
    static func errorDetail(_ body: Data?) -> String {
        guard let body, !body.isEmpty else { return "" }
        if let parsed = S3ErrorBody.parse(body), !parsed.summary.isEmpty {
            return " " + parsed.summary
        }
        let text = String(decoding: body.prefix(200), as: UTF8.self)
            .components(separatedBy: .newlines).joined(separator: " ")
            .trimmingCharacters(in: .whitespaces)
        return text.isEmpty ? "" : " " + text
    }

    private static func isHTMLContentType(_ response: HTTPURLResponse) -> Bool {
        guard let raw = response.value(forHTTPHeaderField: "Content-Type") else { return false }
        let mediaType = raw.split(separator: ";", maxSplits: 1).first?
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .lowercased()
        return mediaType == "text/html" || mediaType == "application/xhtml+xml"
    }

    /// True when an HTTP 404 clearly came from a non-S3 server (e.g. nginx, Apache,
    /// Traefik, or another reverse proxy) rather than an S3-compatible API.
    /// Real S3 providers return either <Error><Code>NoSuchKey</Code>...</Error> XML
    /// on GET or an empty non-HTML body on HEAD.
    private static func isNonS3NotFound(
        response: HTTPURLResponse,
        body: Data?,
        parsedError: S3ErrorBody?
    ) -> Bool {
        if parsedError != nil { return false }
        if isHTMLContentType(response) { return true }
        guard let body, !body.isEmpty else { return false }
        let trimmed = String(decoding: body.prefix(512), as: UTF8.self)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return !trimmed.isEmpty
    }

    /// Tag-free summary of a non-S3 404 response for S3ErrorExplainer.
    private static func nonS3Detail(response: HTTPURLResponse, body: Data?) -> String {
        let server = response.value(forHTTPHeaderField: "Server")?
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let serverPart = (server?.isEmpty == false) ? " (\(server!))" : ""
        if isHTMLContentType(response) {
            return " NonS3Response: text/html\(serverPart)"
        }
        if let body, !body.isEmpty {
            let raw = String(decoding: body.prefix(256), as: UTF8.self)
            let stripped = raw.replacingOccurrences(of: #"(?:<[^>]*>)|[<>]"#, with: " ", options: .regularExpression)
            let collapsed = stripped
                .components(separatedBy: .whitespacesAndNewlines)
                .filter { !$0.isEmpty }
                .joined(separator: " ")
            if !collapsed.isEmpty {
                let excerpt = collapsed.count > 120 ? String(collapsed.prefix(120)) : collapsed
                return " NonS3Response: \(excerpt)\(serverPart)"
            }
        }
        return serverPart.isEmpty ? " NonS3Response" : " NonS3Response:\(serverPart)"
    }

    /// Never interpolate the request: it carries the Authorization header.
    private func describe(_ error: Error) -> String {
        let ns = error as NSError
        return "\(ns.domain) \(ns.code): \(ns.localizedDescription)"
    }
}
