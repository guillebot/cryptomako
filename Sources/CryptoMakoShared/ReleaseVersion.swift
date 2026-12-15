import Foundation

/// Pure release-tag logic behind the app's "Check for Updates" (UpdateChecker).
/// Lives in CryptoMakoShared so SwiftPM tests can cover it; UpdateChecker delegates here.
public enum ReleaseVersion {
    public enum Evaluation: Equatable, Sendable {
        /// The release JSON has no usable tag_name.
        case noRelease
        case updateAvailable(latest: String, htmlURL: URL?)
        case upToDate(latest: String)
    }

    /// "v1.2.3" -> "1.2.3"; drops a "-dev" suffix (swift run builds).
    public static func normalizeTag(_ tag: String) -> String {
        var t = tag.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.lowercased().hasPrefix("v") {
            t = String(t.dropFirst())
        }
        // Drop swift-run suffix for comparison.
        if let range = t.range(of: "-dev") {
            t = String(t[..<range.lowerBound])
        }
        return t
    }

    /// Numeric-ish semver compare: `1.2.3` vs `1.10.0`. Non-numeric segments compare as strings.
    public static func compare(_ lhs: String, _ rhs: String) -> ComparisonResult {
        let left = lhs.split(separator: ".").map(String.init)
        let right = rhs.split(separator: ".").map(String.init)
        let count = max(left.count, right.count)
        for i in 0..<count {
            let a = i < left.count ? left[i] : "0"
            let b = i < right.count ? right[i] : "0"
            if let ai = Int(a), let bi = Int(b) {
                if ai != bi {
                    return ai < bi ? .orderedAscending : .orderedDescending
                }
            } else {
                let c = a.compare(b, options: .numeric)
                if c != .orderedSame {
                    return c
                }
            }
        }
        return .orderedSame
    }

    /// True when the release carries a Mac build (a .dmg asset). A release JSON without an
    /// "assets" key (older callers, tests) is treated as having one.
    public static func hasMacAsset(_ json: [String: Any]) -> Bool {
        guard let assets = json["assets"] else { return true }
        guard let list = assets as? [[String: Any]] else { return false }
        return list.contains { (($0["name"] as? String) ?? "").lowercased().hasSuffix(".dmg") }
    }

    /// Decides from GitHub's releases list (/releases): the newest published, non-prerelease
    /// release that has a Mac dmg. Linux/Windows-only releases are never offered on the Mac.
    public static func evaluate(releases: [[String: Any]], currentMarketing: String) -> Evaluation {
        let candidates = releases.filter { r in
            (r["draft"] as? Bool) != true && (r["prerelease"] as? Bool) != true
                && !((r["tag_name"] as? String) ?? "").isEmpty && hasMacAsset(r)
        }
        let newest = candidates.max { a, b in
            compare(normalizeTag(a["tag_name"] as? String ?? ""), normalizeTag(b["tag_name"] as? String ?? "")) == .orderedAscending
        }
        guard let newest else { return .noRelease }
        return evaluate(release: newest, currentMarketing: currentMarketing)
    }

    /// Decides from one GitHub release JSON object whether to offer an update.
    public static func evaluate(release json: [String: Any], currentMarketing: String) -> Evaluation {
        // GitHub returns a message object for some error shapes even with 200 rarely;
        // empty tag means no usable release.
        guard let tag = json["tag_name"] as? String, !tag.isEmpty else {
            return .noRelease
        }
        // M5: a release without a Mac build is not an update for this Mac.
        guard hasMacAsset(json) else { return .noRelease }
        let latest = normalizeTag(tag)
        let current = normalizeTag(currentMarketing)
        let htmlURL = (json["html_url"] as? String).flatMap(URL.init(string:))
        if compare(latest, current) == .orderedDescending {
            return .updateAvailable(latest: latest, htmlURL: htmlURL)
        }
        return .upToDate(latest: latest)
    }
}
