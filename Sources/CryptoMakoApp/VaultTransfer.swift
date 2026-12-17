import AppKit
import CryptoMakoShared
import LocalAuthentication
import SwiftUI
import UniformTypeIdentifiers

// MARK: - Export / Import vault, Show password (1.2.11)

enum LocalAuth {
    /// Touch ID or the login password. False when cancelled, failed or unavailable.
    @MainActor
    static func confirm(reason: String) async -> Bool {
        let context = LAContext()
        context.localizedCancelTitle = "Cancel"
        var error: NSError?
        guard context.canEvaluatePolicy(.deviceOwnerAuthentication, error: &error) else {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "Can't confirm it's you"
            alert.informativeText = (error?.localizedDescription ?? "Local authentication isn't available.")
                + "\n\nSet a login password (or Touch ID) for this Mac user, then try again."
            alert.runModal()
            return false
        }
        do {
            return try await context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason)
        } catch {
            return false
        }
    }
}

extension UTType {
    static let cryptomakoVault = UTType(exportedAs: "net.gschimmel.cryptomako.vault-export", conformingTo: .data)
}

/// Modal passphrase prompts (AppKit, so they work the same as the other alerts).
enum PassphrasePrompt {
    /// Export: passphrase twice. Returns nil when cancelled.
    @MainActor
    static func askNew(vaultName: String) -> String? {
        while true {
            let alert = NSAlert()
            alert.messageText = "Choose an export passphrase for \(vaultName)"
            alert.informativeText = "The export file is encrypted with this passphrase. You'll need it to import the vault on the other Mac. It is not the vault password. At least \(VaultExportFile.minPassphraseLength) characters."
            let stack = NSStackView(frame: NSRect(x: 0, y: 0, width: 320, height: 58))
            stack.orientation = .vertical
            stack.alignment = .leading
            let first = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 320, height: 24))
            first.placeholderString = "Export passphrase"
            let second = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 320, height: 24))
            second.placeholderString = "Repeat export passphrase"
            first.widthAnchor.constraint(equalToConstant: 320).isActive = true
            second.widthAnchor.constraint(equalToConstant: 320).isActive = true
            stack.addArrangedSubview(first)
            stack.addArrangedSubview(second)
            alert.accessoryView = stack
            alert.addButton(withTitle: "Continue")
            alert.addButton(withTitle: "Cancel")
            alert.window.initialFirstResponder = first
            guard alert.runModal() == .alertFirstButtonReturn else { return nil }
            do {
                try VaultExportFile.checkPassphrase(first.stringValue, confirmation: second.stringValue)
                return first.stringValue
            } catch {
                let problem = NSAlert()
                problem.alertStyle = .warning
                problem.messageText = error.localizedDescription
                problem.runModal()
            }
        }
    }

    /// Import: passphrase once. Returns nil when cancelled.
    @MainActor
    static func askExisting(fileName: String) -> String? {
        let alert = NSAlert()
        alert.messageText = "Enter the export passphrase"
        alert.informativeText = "The passphrase chosen when “\(fileName)” was exported."
        let field = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 320, height: 24))
        field.placeholderString = "Export passphrase"
        alert.accessoryView = field
        alert.addButton(withTitle: "Import")
        alert.addButton(withTitle: "Cancel")
        alert.window.initialFirstResponder = field
        guard alert.runModal() == .alertFirstButtonReturn else { return nil }
        return field.stringValue
    }
}

extension VaultController {
    /// Secrets as saved in this vault's Keychain items (legacy names for the legacy vault).
    func savedSecrets() -> (secretKey: String, password: String) {
        let sk = (try? CredentialStore.readSharedOrLocal(account: files.secretKeyAccount)) ?? secretKey
        let pw = (try? CredentialStore.readSharedOrLocal(account: files.passwordAccount)) ?? password
        return (sk, pw)
    }

    /// "Export Vault…": local auth, export passphrase twice, save panel, encrypted file.
    @MainActor
    func exportVault() async {
        guard await LocalAuth.confirm(reason: "export the vault “\(name)” with its saved passwords") else { return }
        guard let passphrase = PassphrasePrompt.askNew(vaultName: name) else { return }
        let secrets = savedSecrets()
        if secrets.password.isEmpty {
            let warn = NSAlert()
            warn.alertStyle = .warning
            warn.messageText = "No saved vault password for \(name)"
            warn.informativeText = "This Mac has no saved vault password for this vault, so the export won't contain one. Export anyway?"
            warn.addButton(withTitle: "Export Anyway")
            warn.addButton(withTitle: "Cancel")
            guard warn.runModal() == .alertFirstButtonReturn else { return }
        }
        let panel = NSSavePanel()
        panel.title = "Export Vault"
        panel.nameFieldStringValue = VaultImportPlanner.suggestedFileName(vaultName: name)
        panel.allowedContentTypes = [.cryptomakoVault]
        panel.canCreateDirectories = true
        panel.isExtensionHidden = false
        guard panel.runModal() == .OK, let url = panel.url else { return }

        let payload = VaultExportPayload(
            profile: profile,
            s3SecretKey: secrets.secretKey,
            vaultPassword: secrets.password,
            exportedBy: Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
        )
        let done = NSAlert()
        do {
            // Encrypt in memory; only ciphertext is written.
            let data = try await Task.detached(priority: .userInitiated) {
                try VaultExportFile.seal(payload, passphrase: passphrase)
            }.value
            try data.write(to: url, options: [.atomic])
            try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
            Self.log.info?.notice("export: wrote encrypted vault export for \(self.id, privacy: .public)")
            done.messageText = "Exported \(name)"
            done.informativeText = "\(url.path)\n\nThe file is encrypted with the export passphrase. Move it to the other Mac and use Import Vault… there. Delete it afterwards."
            done.addButton(withTitle: "OK")
            done.addButton(withTitle: "Show in Finder")
            if done.runModal() == .alertSecondButtonReturn {
                NSWorkspace.shared.activateFileViewerSelecting([url])
            }
        } catch {
            done.alertStyle = .warning
            done.messageText = "Could not export \(name)"
            done.informativeText = error.localizedDescription
            done.runModal()
        }
    }
}

