import Foundation

// MARK: - Hide from Spotlight (per vault)

/// Per-vault "Hide from Spotlight" (vaults.json key hideFromSpotlight, off by default).
///
/// macOS has no File Provider API to keep a domain out of Spotlight: NSFileProviderDomain
/// has no indexing flag, and NSFileProviderSearching (macOS 26+) only adds server-side
/// search. What Spotlight does honor is a folder whose name ends in ".noindex": it and
/// everything below it stay out of the index. macOS names a domain's CloudStorage folder
/// after the domain displayName ("CryptoMako-<displayName without spaces>"), so while the
/// setting is on the domain is registered as "<Name in Finder>.noindex". Re-adding the
/// domain with the same identifier renames the folder in place (same as a Finder rename),
/// and Spotlight drops the entries under the old name.
public enum SpotlightHiding {
    public static let suffix = ".noindex"
    public static let settingTitle = "Hide from Spotlight"

    /// The displayName to register the domain with.
    public static func domainDisplayName(finderName: String, hidden: Bool) -> String {
        guard hidden, !isNoIndexName(finderName) else { return finderName }
        return finderName + suffix
    }

    /// True when a name already ends in ".noindex" (Spotlight ignores it either way).
    public static func isNoIndexName(_ name: String) -> Bool {
        name.trimmingCharacters(in: .whitespaces).lowercased().hasSuffix(suffix)
    }

    public static let settingHelp = """
        Keeps this vault's Finder location out of Spotlight search. macOS leaves folders whose \
        name ends in ".noindex" out of its index, so while this is on the vault is registered in \
        Finder as "<Name in Finder>.noindex" and its folder becomes \
        ~/Library/CloudStorage/CryptoMako-<Name in Finder>.noindex. Existing Spotlight entries \
        for the vault are dropped when the folder is renamed. Turning it off restores the name.
        """

    public static let limitsNote = """
        While hidden, Finder shows the ".noindex" suffix after the vault's name. Not covered: \
        copies opened, exported or saved outside the vault's Finder location, and names other \
        apps keep in their own recent-items lists.
        """
}
