import Foundation
#if canImport(FoundationXML)
import FoundationXML
#endif

/// The `<Error>` document S3 and MinIO return with a 4xx/5xx.
public struct S3ErrorBody: Equatable, Sendable {
    public var code: String?
    public var message: String?
    public var bucketName: String?

    public init(code: String? = nil, message: String? = nil, bucketName: String? = nil) {
        self.code = code
        self.message = message
        self.bucketName = bucketName
    }

    /// nil when the body is not an S3 error document.
    public static func parse(_ data: Data) -> S3ErrorBody? {
        let delegate = ErrorXMLDelegate()
        let parser = XMLParser(data: data)
        parser.delegate = delegate
        parser.shouldResolveExternalEntities = false
        _ = parser.parse()
        guard delegate.sawError, delegate.body.code != nil || delegate.body.message != nil else { return nil }
        return delegate.body
    }

    /// Accepts a string that may embed the XML (older transport messages carried it raw).
    public static func parse(embeddedIn text: String) -> S3ErrorBody? {
        guard let start = text.range(of: "<Error>") ?? text.range(of: "<Error ") else { return nil }
        var xml = String(text[start.lowerBound...])
        if let end = xml.range(of: "</Error>") {
            xml = String(xml[..<end.upperBound])
        } else {
            xml += "</Error>" // body was cut at 512 bytes; keep whatever fields survived
        }
        return parse(Data(xml.utf8))
    }

    /// "Code: Message" for logs and the transport error text.
    public var summary: String {
        switch (code, message) {
        case let (code?, message?): return "\(code): \(message)"
        case let (code?, nil): return code
        case let (nil, message?): return message
        default: return ""
        }
    }

    private final class ErrorXMLDelegate: NSObject, XMLParserDelegate {
        var body = S3ErrorBody()
        var sawError = false
        private var depth = 0
        private var current: String?
        private var text = ""

        func parser(_ parser: XMLParser, didStartElement elementName: String, namespaceURI: String?,
                    qualifiedName qName: String?, attributes attributeDict: [String: String] = [:]) {
            depth += 1
            if depth == 1 { sawError = elementName == "Error" }
            current = depth == 2 ? elementName : nil
            text = ""
        }

        func parser(_ parser: XMLParser, foundCharacters string: String) {
            if current != nil { text += string }
        }

        func parser(_ parser: XMLParser, didEndElement elementName: String, namespaceURI: String?,
                    qualifiedName qName: String?) {
            if depth == 2, sawError {
                let value = text.trimmingCharacters(in: .whitespacesAndNewlines)
                if !value.isEmpty {
                    switch elementName {
                    case "Code": body.code = value
                    case "Message": body.message = value
                    case "BucketName": body.bucketName = value
                    default: break
                    }
                }
            }
            current = nil
            depth -= 1
        }
    }
}

/// What went wrong on one S3 request, recovered from an ObjectStoreError message.
public struct S3FailureDetail: Equatable, Sendable {
    public var status: Int?
    public var method: String?
    public var key: String?
    public var code: String?
    public var message: String?

    public init(status: Int? = nil, method: String? = nil, key: String? = nil, code: String? = nil, message: String? = nil) {
        self.status = status
        self.method = method
        self.key = key
        self.code = code
        self.message = message
    }

    public var isWrite: Bool { ["PUT", "DELETE", "POST"].contains(method ?? "") }
}

/// Turns S3 failures into sentences for the Add Vault / Create New Vault sheet and the CLI.
public enum S3ErrorExplainer {
    /// Parses S3ObjectStore's transport text, e.g.
    /// `access denied for masterkey.cryptomator (HTTP 403, PUT) AccessDenied: Access Denied.`,
    /// and the pre-1.2.2 form that ended in raw XML. nil when it is not an HTTP failure.
    public static func detail(fromTransportMessage text: String) -> S3FailureDetail? {
        guard let status = firstMatch(#"HTTP (\d{3})"#, in: text).flatMap(Int.init) else { return nil }
        var detail = S3FailureDetail(status: status)
        detail.method = firstMatch(#"\b(GET|HEAD|PUT|DELETE|POST)\)"#, in: text)
        detail.key = firstMatch(#"^(?:access denied for|HTTP \d{3} for) (.+?) \("#, in: text)
        if let body = S3ErrorBody.parse(embeddedIn: text) {
            detail.code = body.code
            detail.message = body.message
        } else if let close = text.range(of: ") ") {
            let tail = String(text[close.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
            if let colon = tail.range(of: ": "), !tail[..<colon.lowerBound].contains(" ") {
                detail.code = String(tail[..<colon.lowerBound])
                detail.message = String(tail[colon.upperBound...])
            } else if !tail.isEmpty, !tail.contains(" ") {
                detail.code = tail
            }
        }
        return detail
    }

    /// Plain-language text for any error; non-S3 errors keep their own description.
    public static func humanReadable(_ error: Error, bucket: String?) -> String {
        let text: String
        if case ObjectStoreError.transport(let message) = error {
            text = message
        } else {
            text = error.localizedDescription
        }
        guard let detail = detail(fromTransportMessage: text) else { return text }
        return explain(detail, bucket: bucket)
    }

    public static func explain(_ detail: S3FailureDetail, bucket: String?) -> String {
        let name = bucket.map { "“\($0)”" } ?? "this bucket"
        let what = [detail.method, detail.key].compactMap { $0 }.joined(separator: " ")
        let reference = " (S3 \(detail.code ?? "HTTP \(detail.status ?? 0)")\(what.isEmpty ? "" : " on \(what)"))"
        // A 403 without a body (HEAD) is treated like AccessDenied.
        // A 404 that reached transport without an S3 error code is a non-S3 HTTP 404.
        let code = detail.code ?? (detail.status == 403 ? "AccessDenied" : detail.status == 404 ? "NonS3Response" : nil)
        switch code {
        case "AccessDenied"?:
            if detail.method == "DELETE" {
                return "This access key can write to bucket \(name) but isn't allowed to delete from it\(reference). "
                    + "A vault needs s3:DeleteObject as well as s3:PutObject (renames and moves delete the old copy). "
                    + "On MinIO (TrueNAS), give the key the readwrite policy."
            }
            if detail.isWrite {
                return "This access key can read bucket \(name) but isn't allowed to write to it\(reference). "
                    + "Creating and using a vault needs s3:PutObject and s3:DeleteObject on the bucket. "
                    + "On MinIO (TrueNAS), give the key the readwrite policy, or a policy that allows those actions on arn:aws:s3:::\(bucket ?? "BUCKET")/*."
            }
            return "This access key isn't allowed to read bucket \(name)\(reference). "
                + "It needs s3:ListBucket and s3:GetObject (and s3:PutObject / s3:DeleteObject to write). "
                + "On MinIO (TrueNAS), give the key the readwrite policy. If the key should have access, re-check the secret key."
        case "SignatureDoesNotMatch"?:
            return "The secret key doesn't match this access key\(reference). Paste the secret key again (watch for spaces at either end) and check the region."
        case "InvalidAccessKeyId"?:
            return "The server doesn't recognize this access key\(reference). Check it for typos, make sure it still exists and is enabled (MinIO console › Access Keys), and that the endpoint points at the right server."
        case "NoSuchBucket"?:
            return "Bucket \(name) doesn't exist on this server\(reference). Bucket names are case-sensitive; check the name or create the bucket first."
        case "RequestTimeTooSkewed"?:
            return "The server rejected the request because this Mac's clock and the server's clock differ too much\(reference). Fix the date and time on either side."
        case "InvalidBucketName"?:
            return "\(name.prefix(1).uppercased() + name.dropFirst()) isn't a valid bucket name\(reference)."
        case "NonS3Response"?:
            let detailSuffix = detail.message.map { ": \($0)" } ?? ""
            let target = what.isEmpty ? "" : " on \(what)"
            return "The endpoint returned HTTP 404\(target) that is not an S3 API response\(detailSuffix). "
                + "Check the endpoint URL, hostname/Host header routing, and reverse proxy configuration to make sure it forwards to your S3 server."
        default:
            var summary = [detail.code, detail.message].compactMap { $0 }.joined(separator: ": ")
            while summary.hasSuffix(".") { summary.removeLast() }
            let status = detail.status.map { "HTTP \($0)" } ?? "error"
            return "The S3 server returned \(status)\(what.isEmpty ? "" : " for \(what)")\(summary.isEmpty ? "" : ": \(summary)")."
        }
    }

    private static func firstMatch(_ pattern: String, in text: String) -> String? {
        guard let regex = try? NSRegularExpression(pattern: pattern),
              let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              match.numberOfRanges > 1,
              let range = Range(match.range(at: 1), in: text) else { return nil }
        return String(text[range])
    }
}
