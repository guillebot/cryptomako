import Foundation

// MARK: - Share vault payload (1.2.11)

/// Cross-platform "Share vault" string (docs/vault-share-format.md):
///
///     cryptomako-vault:1: + base64url (no padding) of UTF-8 JSON
///     {"v":1,"name":…,"endpoint":…,"region":…,"bucket":…,"prefix":…,"pathStyle":bool,
///      "accessKeyId":…,"secretAccessKey":…,"vaultPassword":…}
///
/// Unlike the .cryptomako-vault export file, the payload is NOT encrypted: anyone who
/// sees it (or its QR code) has the vault password and the S3 secret key.
public struct VaultSharePayload: Equatable, Sendable {
    public static let prefix = "cryptomako-vault:1:"
    public static let version = 1

    public var name: String
    public var endpoint: String
    public var region: String
    public var bucket: String
    public var prefix: String
    public var pathStyle: Bool
    public var accessKeyId: String
    public var secretAccessKey: String
    public var vaultPassword: String

    public static let defaultRegion = "us-east-1"
    public static let defaultPathStyle = true

    public init(
        name: String, endpoint: String, region: String = defaultRegion, bucket: String,
        prefix: String = "", pathStyle: Bool = defaultPathStyle, accessKeyId: String,
        secretAccessKey: String, vaultPassword: String
    ) {
        self.name = name
        self.endpoint = endpoint
        self.region = region
        self.bucket = bucket
        self.prefix = prefix
        self.pathStyle = pathStyle
        self.accessKeyId = accessKeyId
        self.secretAccessKey = secretAccessKey
        self.vaultPassword = vaultPassword
    }

    public enum ShareError: Error, LocalizedError, Equatable {
        case notASharePayload
        case invalidBase64
        case invalidJSON
        case unsupportedVersion(Int)
        case missingField(String)
        /// The endpoint is not an https:// URL with a host, or carries credentials.
        case invalidEndpoint

        public var errorDescription: String? {
            switch self {
            case .notASharePayload: return "This isn't a CryptoMako share string (it should start with \(VaultSharePayload.prefix))."
            case .invalidBase64: return "The share string is damaged (invalid encoding)."
            case .invalidJSON: return "The share string is damaged (invalid contents)."
            case .unsupportedVersion(let v): return "This share string uses version \(v), which this version of CryptoMako can't read. Update CryptoMako."
            case .missingField(let f): return "The share string has no \(f)."
            case .invalidEndpoint: return "The share string's endpoint must be an https:// address without a user name or password."
            }
        }
    }

    // MARK: Encode

    /// JSON with the keys in the documented order.
    public func jsonData() throws -> Data {
        var o: [String: Any] = [
            "v": Self.version,
            "name": name,
            "endpoint": endpoint,
            "region": region,
            "bucket": bucket,
            "prefix": prefix,
            "pathStyle": pathStyle,
            "accessKeyId": accessKeyId,
            "secretAccessKey": secretAccessKey,
            "vaultPassword": vaultPassword,
        ]
        o = o.filter { !($0.value is NSNull) }
        return try JSONSerialization.data(withJSONObject: o, options: [.sortedKeys, .withoutEscapingSlashes])
    }

    public func encoded() throws -> String {
        Self.prefix + Self.base64urlEncode(try jsonData())
    }

    public static func base64urlEncode(_ data: Data) -> String {
        data.base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }

    /// Accepts padded or unpadded base64url; also tolerates standard base64 (+ /).
    public static func base64urlDecode(_ s: String) -> Data? {
        var t = s.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        guard !t.contains("=") || t.hasSuffix("=") else { return nil }
        let rem = t.count % 4
        if rem == 1 { return nil }
        if rem > 0 { t += String(repeating: "=", count: 4 - rem) }
        return Data(base64Encoded: t)
    }

    // MARK: Decode

    /// Parses a share string. Surrounding whitespace (e.g. a trailing newline from a
    /// copy) is ignored. Unknown JSON keys are ignored; missing prefix, region or
    /// pathStyle fall back to "", "us-east-1" and true.
    public static func decode(_ raw: String) throws -> VaultSharePayload {
        let s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard s.hasPrefix("cryptomako-vault:") else { throw ShareError.notASharePayload }
        guard s.hasPrefix(prefix) else {
            let rest = s.dropFirst("cryptomako-vault:".count)
            let v = Int(rest.prefix(while: { $0.isNumber })) ?? -1
            throw ShareError.unsupportedVersion(v)
        }
        let body = String(s.dropFirst(prefix.count))
        guard !body.isEmpty, let data = base64urlDecode(body) else { throw ShareError.invalidBase64 }
        guard let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            throw ShareError.invalidJSON
        }
        if let v = obj["v"] {
            guard let n = (v as? NSNumber)?.intValue, CFGetTypeID(v as CFTypeRef) != CFBooleanGetTypeID() else {
                throw ShareError.invalidJSON
            }
            if n != version { throw ShareError.unsupportedVersion(n) }
        }
        func str(_ key: String) throws -> String? {
            guard let v = obj[key], !(v is NSNull) else { return nil }
            guard let s = v as? String else { throw ShareError.invalidJSON }
            return s
        }
        guard let name = try str("name"), !name.trimmingCharacters(in: .whitespaces).isEmpty else {
            throw ShareError.missingField("vault name")
        }
        guard let endpoint = try str("endpoint"), !endpoint.isEmpty else { throw ShareError.missingField("endpoint") }
        guard isAcceptableEndpoint(endpoint) else { throw ShareError.invalidEndpoint }
        guard let bucket = try str("bucket"), !bucket.isEmpty else { throw ShareError.missingField("bucket") }
        var pathStyle = defaultPathStyle
        if let v = obj["pathStyle"], !(v is NSNull) {
            guard let n = v as? NSNumber, CFGetTypeID(v as CFTypeRef) == CFBooleanGetTypeID() else { throw ShareError.invalidJSON }
            pathStyle = n.boolValue
        }
        let region = try str("region").flatMap { $0.isEmpty ? nil : $0 } ?? defaultRegion
        return VaultSharePayload(
            name: name,
            endpoint: endpoint,
            region: region,
            bucket: bucket,
            prefix: try str("prefix") ?? "",
            pathStyle: pathStyle,
            accessKeyId: try str("accessKeyId") ?? "",
            secretAccessKey: try str("secretAccessKey") ?? "",
            vaultPassword: try str("vaultPassword") ?? ""
        )
    }

    /// Every CryptoMako S3 client requires HTTPS and rejects URL userinfo; refuse
    /// such a vault at import instead of creating one that can never connect.
    static func isAcceptableEndpoint(_ endpoint: String) -> Bool {
        guard let url = URL(string: endpoint.trimmingCharacters(in: .whitespaces)),
              url.scheme?.lowercased() == "https",
              let host = url.host, !host.isEmpty,
              url.user == nil, url.password == nil
        else { return false }
        return true
    }

    public static func looksLikeSharePayload(_ s: String) -> Bool {
        s.trimmingCharacters(in: .whitespacesAndNewlines).hasPrefix("cryptomako-vault:")
    }

    // MARK: Profiles

    /// The share payload for a vault profile and its saved secrets.
    public init(profile: VaultProfile, secretAccessKey: String, vaultPassword: String) {
        let s = profile.settings
        var pathStyle = Self.defaultPathStyle
        if case .bool(let b)? = s.unknownKeys["pathStyle"] { pathStyle = b }
        self.init(
            name: profile.name,
            endpoint: s.endpoint,
            region: s.region.isEmpty ? Self.defaultRegion : s.region,
            bucket: s.bucket,
            prefix: s.prefix,
            pathStyle: pathStyle,
            accessKeyId: s.accessKey,
            secretAccessKey: secretAccessKey,
            vaultPassword: vaultPassword
        )
    }

    /// Settings for an imported vault. A non-default pathStyle is kept as the
    /// vaults.json key "pathStyle" (the key Windows and Linux use).
    public func settings() -> VaultSettings {
        var s = VaultSettings(
            storageMode: .s3,
            endpoint: endpoint,
            region: region,
            bucket: bucket,
            prefix: prefix,
            accessKey: accessKeyId
        )
        if pathStyle != Self.defaultPathStyle {
            s.unknownKeys["pathStyle"] = .bool(pathStyle)
        }
        return s
    }

    /// As an export payload, so import uses the same planner (new id, non-legacy,
    /// unique name).
    public func exportPayload() -> VaultExportPayload {
        let profile = VaultProfile(name: name, settings: settings(), usesLegacyStorage: false)
        return VaultExportPayload(profile: profile, s3SecretKey: secretAccessKey, vaultPassword: vaultPassword)
    }
}
