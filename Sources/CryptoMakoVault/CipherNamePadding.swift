import Foundation
import os

/// Encrypted names are base64url. CryptoMako writes them padded with "=", but
/// Windows CryptoMako (before 1.2.7) wrote them without padding, e.g.
/// "3J-eFA2amSk9v6sUF8kqxP4w1T4v9LY.c9r". Readers accept both; writers keep padding.
public enum CipherNamePadding {
    private static let log = Logger(subsystem: "net.gschimmel.cryptomako", category: "vault")

    /// Re-pads a base64url string (without ".c9r") to a multiple of 4 with "=".
    public static func padded(_ bare: String) -> String {
        let rem = bare.utf8.count % 4
        guard rem != 0 else { return bare }
        return bare + String(repeating: "=", count: 4 - rem)
    }

    /// Drops trailing "=" padding.
    public static func unpadded(_ bare: String) -> String {
        var s = Substring(bare)
        while s.hasSuffix("=") { s = s.dropLast() }
        return String(s)
    }

    /// The other spelling (padded <-> unpadded) of a stored "<name>.c9r" object key,
    /// or nil when both spellings are the same (no padding needed).
    public static func twinKey(_ key: String) -> String? {
        guard key.hasSuffix(".c9r") else { return nil }
        let slash = key.lastIndex(of: "/").map { key.index(after: $0) } ?? key.startIndex
        let dir = String(key[..<slash])
        let bare = String(key[slash...].dropLast(4))
        let other = bare.hasSuffix("=") ? unpadded(bare) : padded(bare)
        return other == bare ? nil : dir + other + ".c9r"
    }

    /// When a padded and an unpadded entry decrypt to the same name, keep one:
    /// the most recently modified (the first listed on a tie).
    public static func dedupe(_ nodes: [VaultNode]) -> [VaultNode] {
        var index: [String: Int] = [:]
        var out: [VaultNode] = []
        out.reserveCapacity(nodes.count)
        for node in nodes {
            let groupKey = node.kind.rawValue + "/" + node.cleartextName
            guard let i = index[groupKey] else {
                index[groupKey] = out.count
                out.append(node)
                continue
            }
            let kept = out[i]
            let keepNew = (node.modified ?? .distantPast) > (kept.modified ?? .distantPast)
            log.notice("Duplicate encrypted names for one file (padded and unpadded): showing \(keepNew ? node.ciphertextKey : kept.ciphertextKey, privacy: .public), hiding \(keepNew ? kept.ciphertextKey : node.ciphertextKey, privacy: .public)")
            if keepNew {
                var winner = node
                var loser = kept
                winner.shadows = loser.shadows
                loser.shadows = []
                winner.shadows.append(loser)
                out[i] = winner
            } else {
                out[i].shadows.append(node)
            }
        }
        return out
    }
}
