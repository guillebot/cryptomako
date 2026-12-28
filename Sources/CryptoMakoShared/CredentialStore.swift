import Foundation
import Security

/// Keychain-backed storage for the two secrets, shared between the host app and
/// the File Provider extension via a keychain access group.
///
/// Uses the **data-protection Keychain** (`kSecUseDataProtectionKeychain`).
/// Access is entitlement-based (keychain-access-groups), not code-signature ACL,
/// so Debug rebuilds no longer spam "Always Allow" for CryptoMakoFileProvider.
///
/// `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`: never syncs to iCloud
/// Keychain; readable once the Mac has unlocked after boot (needed for the
/// File Provider, which may run before a GUI session is fully up).
public enum CredentialStore {
    public enum StoreError: Error, LocalizedError {
        case unhandled(OSStatus)
        case notFound

        public var errorDescription: String? {
            switch self {
            case .notFound:
                return "credential not found in keychain"
            case .unhandled(let status):
                let message = SecCopyErrorMessageString(status, nil) as String? ?? "unknown"
                return "keychain error \(status): \(message)"
            }
        }
    }

    /// Keychain calls behind `save`, `read`, and `delete` (tests inject a fake).
    struct KeychainOps: Sendable {
        var add: @Sendable ([String: Any]) -> OSStatus
        var update: @Sendable ([String: Any], [String: Any]) -> OSStatus
        var delete: @Sendable ([String: Any]) -> OSStatus
        var copyMatching: @Sendable ([String: Any]) -> (OSStatus, Data?)

        static let system = KeychainOps(
            add: { SecItemAdd($0 as CFDictionary, nil) },
            update: { SecItemUpdate($0 as CFDictionary, $1 as CFDictionary) },
            delete: { SecItemDelete($0 as CFDictionary) },
            copyMatching: { query in
                var item: CFTypeRef?
                let status = SecItemCopyMatching(query as CFDictionary, &item)
                return (status, item as? Data)
            }
        )
    }

    public static func save(_ value: String, account: String, useAccessGroup: Bool = true) throws {
        try save(value, account: account, useAccessGroup: useAccessGroup, ops: .system)
    }

    /// Updates the item in place and adds it only when it is missing (security review
    /// M5). Nothing is deleted first, so a failed write keeps the previous secret.
    ///
    /// Never calls `deleteClassic` after saving: on macOS, passing a Data Protection
    /// `kSecAttrAccessGroup` to `SecItemDelete` routes to `secd` even without
    /// `kSecUseDataProtectionKeychain: true`, which would delete the item just saved.
    /// Legacy classic items are cleaned up only during one-shot migration in `read`.
    static func save(_ value: String, account: String, useAccessGroup: Bool, ops: KeychainOps) throws {
        let query = baseQuery(account: account, useAccessGroup: useAccessGroup)
        let attributes: [String: Any] = [
            kSecValueData as String: Data(value.utf8),
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        var status = ops.update(query, attributes)
        if status == errSecItemNotFound {
            var addQuery = query
            addQuery.merge(attributes) { _, new in new }
            status = ops.add(addQuery)
            if status == errSecDuplicateItem {
                // Another process added it in between: update that one.
                status = ops.update(query, attributes)
            }
        }
        guard status == errSecSuccess else {
            throw StoreError.unhandled(status)
        }
    }

    public static func read(account: String, useAccessGroup: Bool = true) throws -> String {
        try read(account: account, useAccessGroup: useAccessGroup, ops: .system)
    }

    static func read(account: String, useAccessGroup: Bool, ops: KeychainOps) throws -> String {
        var query = baseQuery(account: account, useAccessGroup: useAccessGroup)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne

        let (status, data) = ops.copyMatching(query)
        if status == errSecItemNotFound {
            // One-shot migration from pre-DP classic (file-based) Keychain items.
            // Only remove the classic copy after the Data Protection save succeeds.
            if let migrated = try? readClassic(account: account, ops: ops) {
                if (try? save(migrated, account: account, useAccessGroup: useAccessGroup, ops: ops)) != nil {
                    deleteClassic(account: account, ops: ops)
                }
                return migrated
            }
            throw StoreError.notFound
        }
        guard status == errSecSuccess,
              let data,
              let value = String(data: data, encoding: .utf8)
        else {
            throw StoreError.unhandled(status)
        }
        return value
    }

    /// Unsigned SwiftPM builds have no `keychain-access-groups` entitlement and
    /// fail with `errSecMissingEntitlement`; fall back to an unshared item so the
    /// CLI and `swift run` GUI still work before a signing identity exists.
    public static func saveSharedOrLocal(_ value: String, account: String) throws {
        do {
            try save(value, account: account, useAccessGroup: true)
        } catch {
            try save(value, account: account, useAccessGroup: false)
        }
    }

    public static func readSharedOrLocal(account: String) throws -> String {
        do {
            return try read(account: account, useAccessGroup: true)
        } catch {
            do {
                return try read(account: account, useAccessGroup: false)
            } catch let localError {
                if case StoreError.notFound = error {
                    throw localError
                }
                throw error
            }
        }
    }

    public static func delete(account: String, useAccessGroup: Bool = true) {
        delete(account: account, useAccessGroup: useAccessGroup, ops: .system)
    }

    static func delete(account: String, useAccessGroup: Bool, ops: KeychainOps) {
        _ = ops.delete(baseQuery(account: account, useAccessGroup: useAccessGroup))
        deleteClassic(account: account, ops: ops)
    }

    // MARK: - Data-protection queries

    private static func baseQuery(account: String, useAccessGroup: Bool) -> [String: Any] {
        var query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: AppIdentifiers.keychainService,
            kSecAttrAccount as String: account,
            kSecUseDataProtectionKeychain as String: true,
        ]
        // Unsigned SwiftPM builds have no entitlement, so an access group would fail.
        if useAccessGroup {
            query[kSecAttrAccessGroup as String] = AppIdentifiers.keychainAccessGroup
        }
        return query
    }

    // MARK: - Classic (file-based) Keychain — one-shot migration only

    /// Explicitly targets the legacy file-based Keychain (`kSecUseDataProtectionKeychain: false`)
    /// and never passes `kSecAttrAccessGroup`, so it cannot route to `secd` or trigger `-34018`.
    private static func classicBaseQuery(account: String) -> [String: Any] {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: AppIdentifiers.keychainService,
            kSecAttrAccount as String: account,
            kSecUseDataProtectionKeychain as String: false,
        ]
    }

    private static func readClassic(account: String, ops: KeychainOps) throws -> String {
        var query = classicBaseQuery(account: account)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        let (status, data) = ops.copyMatching(query)
        if status == errSecSuccess,
           let data,
           let value = String(data: data, encoding: .utf8)
        {
            return value
        }
        throw StoreError.notFound
    }

    private static func deleteClassic(account: String, ops: KeychainOps = .system) {
        _ = ops.delete(classicBaseQuery(account: account))
    }
}
