import Foundation

/// Labels and helper text of the vault connection form (Add Vault, Edit, Create New
/// Vault). Same wording as Windows and iOS ("Access key ID", "Secret access key").
public enum VaultFieldLabels {
    public static let endpoint = "Endpoint URL"
    public static let endpointPrompt = "https://s3.example.com"
    public static let endpointHelp = "Your provider's S3 API address (not its web console), without the bucket name."
    public static let region = "Region"
    public static let regionPrompt = "us-east-1"
    public static let regionHelp = "Use us-east-1 if your provider doesn't name one (Cloudflare R2: auto)."
    public static let bucket = "Bucket"
    public static let bucketPrompt = "my-bucket"
    public static let prefix = "Prefix (optional folder inside the bucket)"
    public static let prefixPrompt = "Empty, or a folder such as vaults/photos/"
    public static let accessKeyID = "Access key ID"
    public static let accessKeyIDPrompt = "The key's ID, e.g. AKIA…"
    public static let secretAccessKey = "Secret access key"
    public static let secretAccessKeyPrompt = "Shown once when the access key was created"
    public static let secretAccessKeyKeepPrompt = "Leave empty to keep the saved one"
    public static let vaultPassword = "Vault password"
    public static let vaultPasswordKeepPrompt = "Leave empty to keep the saved one"
    public static let localFolder = "Local vault folder"
    public static let vaultName = "Vault name"
    public static let vaultNameHelp = "Shown in CryptoMako and the menu bar. Letters, numbers, spaces, - _ . ( ); up to \(VaultFinderName.maxLength) characters."
    public static let finderName = "Name in Finder (optional)"

    public static func finderNameHelp(vaultName: String) -> String {
        let shown = VaultFinderName.defaultFinderName(forVaultName: vaultName)
        return "Leave empty to use the vault name, “\(shown)”. " + finderSidebarNote(shown)
    }

    /// macOS adds the app name in front of the domain displayName in Finder when two or
    /// more vaults are mounted; with a single mounted vault, Finder shows just "CryptoMako".
    public static func finderSidebarNote(_ displayName: String) -> String {
        "Finder shows “\(VaultFinderName.sidebarName(forDisplayName: displayName))” when 2+ vaults are mounted, or just “CryptoMako” when only 1 vault is mounted (Hide from Spotlight adds “.noindex”)."
    }

    public static let missingBucket = "Enter the bucket."
    public static let missingAccessKeyID = "Enter the access key ID."
    public static let missingSecretAccessKey = "Enter the secret access key."
}
