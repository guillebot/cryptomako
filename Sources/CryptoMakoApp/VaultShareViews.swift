import AppKit
import CoreImage
import CoreImage.CIFilterBuiltins
import CryptoMakoShared
import SwiftUI

// MARK: - Share vault window (1.2.11)

/// Copies a value to the pasteboard and clears it after 60 s, but only if the
/// pasteboard still holds that same copy (its changeCount hasn't moved).
@MainActor
enum PasteboardCleaner {
    static let clearAfterSeconds: UInt64 = 60
    private static var pending: (changeCount: Int, task: Task<Void, Never>)?

    static func copy(_ value: String) {
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(value, forType: .string)
        let count = pb.changeCount
        pending?.task.cancel()
        let task = Task { @MainActor in
            try? await Task.sleep(nanoseconds: clearAfterSeconds * 1_000_000_000)
            guard !Task.isCancelled else { return }
            clearIfUnchanged(changeCount: count)
        }
        pending = (count, task)
    }

    static func clearIfUnchanged(changeCount: Int) {
        let pb = NSPasteboard.general
        guard pb.changeCount == changeCount else { return }
        pb.clearContents()
    }

    /// Called when the share window closes: clear now if our copy is still there.
    static func clearPendingNow() {
        guard let p = pending else { return }
        p.task.cancel()
        clearIfUnchanged(changeCount: p.changeCount)
        pending = nil
    }
}

enum ShareQRCode {
    /// QR code for the payload, error correction level M.
    static func image(for text: String, scale: CGFloat = 6) -> NSImage? {
        let filter = CIFilter.qrCodeGenerator()
        filter.message = Data(text.utf8)
        filter.correctionLevel = "M"
        guard let output = filter.outputImage else { return nil }
        let scaled = output.transformed(by: CGAffineTransform(scaleX: scale, y: scale))
        let rep = NSCIImageRep(ciImage: scaled)
        let image = NSImage(size: rep.size)
        image.addRepresentation(rep)
        return image
    }
}

@MainActor
final class ShareWindowController: NSObject, NSWindowDelegate {
    private static var open: [String: ShareWindowController] = [:]
    private var window: NSWindow?
    private let vaultID: String

    private init(vaultID: String) { self.vaultID = vaultID }

    /// "Share Vault…": local auth, then a small window with the fields, payload and QR.
    static func show(vault: VaultController) async {
        if let existing = open[vault.id], let w = existing.window {
            w.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            return
        }
        guard await LocalAuth.confirm(reason: "share the vault \(vault.name) with its saved passwords") else { return }
        let secrets = vault.savedSecrets()
        let payload = VaultSharePayload(profile: vault.profile, secretAccessKey: secrets.secretKey, vaultPassword: secrets.password)
        let controller = ShareWindowController(vaultID: vault.id)
        let view = ShareVaultView(vault: vault, payload: payload) { [weak controller] in controller?.close() }
        let w = NSWindow(contentViewController: NSHostingController(rootView: view))
        w.title = "Share \(vault.name)"
        w.styleMask = [.titled, .closable]
        w.isReleasedWhenClosed = false
        w.delegate = controller
        w.center()
        controller.window = w
        open[vault.id] = controller
        w.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    func close() {
        window?.close()
    }

    func windowWillClose(_ notification: Notification) {
        PasteboardCleaner.clearPendingNow()
        window = nil
        Self.open[vaultID] = nil
    }
}

struct ShareVaultView: View {
    @ObservedObject var vault: VaultController
    let payload: VaultSharePayload
    let close: () -> Void

    @State private var revealSecret = false
    @State private var revealPassword = false
    @State private var revealPayload = false
    @State private var copied: String?

    private var payloadString: String { (try? payload.encoded()) ?? "" }

    var body: some View {
        HStack(alignment: .top, spacing: 18) {
            VStack(alignment: .leading, spacing: 8) {
                Text("Share \(vault.name)").appFont(.headline)
                Label("Anyone who can see or scan this can open the vault and its bucket.", systemImage: "exclamationmark.triangle.fill")
                    .foregroundStyle(.orange)
                    .appFont(.caption)
                    .fixedSize(horizontal: false, vertical: true)
                field("Name", payload.name)
                field("Endpoint", payload.endpoint)
                field("Region", payload.region)
                field("Bucket", payload.bucket)
                field("Prefix", payload.prefix)
                field("Path style", payload.pathStyle ? "true" : "false")
                field("Access key ID", payload.accessKeyId)
                secretField("S3 secret key", payload.secretAccessKey, revealed: $revealSecret)
                secretField("Vault password", payload.vaultPassword, revealed: $revealPassword)
                Divider()
                HStack {
                    Text("Share string").appFont(.caption, weight: .medium)
                    Spacer()
                    Button(revealPayload ? "Hide" : "Reveal") { revealPayload.toggle() }
                    copyButton("payload", payloadString)
                }
                Text(revealPayload ? payloadString : String(repeating: "•", count: 48))
                    .font(.system(.caption, design: .monospaced))
                    .textSelection(.enabled)
                    .lineLimit(revealPayload ? 8 : 1)
                    .truncationMode(.middle)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Text("Copied values are cleared from the clipboard after 60 s.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                HStack {
                    Spacer()
                    Button("Done") { close() }
                        .keyboardShortcut(.defaultAction)
                }
            }
            .frame(width: 380)
            VStack(spacing: 6) {
                if let qr = ShareQRCode.image(for: payloadString) {
                    Image(nsImage: qr)
                        .interpolation(.none)
                        .resizable()
                        .frame(width: 240, height: 240)
                        .background(Color.white)
                } else {
                    Text("The share string is too long for a QR code. Copy it instead.")
                        .appFont(.caption)
                        .frame(width: 240)
                }
                Text("Scan with CryptoMako on another device, or copy the share string.")
                    .appFont(.caption2)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                    .frame(width: 240)
            }
        }
        .padding(20)
        .onReceive(vault.lockEvents) { _ in
            // Closes when this vault locks (Lock, Lock All, sleep, quit).
            close()
        }
        .onReceive(DistributedNotificationCenter.default().publisher(for: Notification.Name("com.apple.screenIsLocked"))) { _ in
            close()
        }
        .onReceive(NSWorkspace.shared.notificationCenter.publisher(for: NSWorkspace.willSleepNotification)) { _ in
            close()
        }
    }

    private func field(_ label: String, _ value: String) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(label).appFont(.caption, weight: .medium).frame(width: 100, alignment: .trailing)
            Text(value.isEmpty ? "(empty)" : value)
                .font(.system(.body, design: .monospaced))
                .textSelection(.enabled)
                .lineLimit(2)
                .foregroundStyle(value.isEmpty ? .secondary : .primary)
            Spacer(minLength: 4)
            copyButton(label, value)
        }
    }

    private func secretField(_ label: String, _ value: String, revealed: Binding<Bool>) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(label).appFont(.caption, weight: .medium).frame(width: 100, alignment: .trailing)
            Text(value.isEmpty ? "(not saved on this Mac)" : (revealed.wrappedValue ? value : String(repeating: "•", count: 12)))
                .font(.system(.body, design: .monospaced))
                .textSelection(.enabled)
                .lineLimit(2)
                .foregroundStyle(value.isEmpty ? .secondary : .primary)
            Spacer(minLength: 4)
            Button(revealed.wrappedValue ? "Hide" : "Reveal") { revealed.wrappedValue.toggle() }
                .disabled(value.isEmpty)
            copyButton(label, value)
        }
    }

    private func copyButton(_ key: String, _ value: String) -> some View {
        Button(copied == key ? "Copied" : "Copy") {
            PasteboardCleaner.copy(value)
            copied = key
        }
        .disabled(value.isEmpty)
    }
}

// MARK: - Import vault sheet (file or pasted share string)

struct ImportVaultSheet: View {
    @EnvironmentObject private var model: VaultAppModel
    @Environment(\.dismiss) private var dismiss
    @State private var pasted = ""
    @State private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Import Vault").appFont(.headline)
            Text("Add a vault exported by CryptoMako on another Mac or device.")
                .appFont(.callout)
                .foregroundStyle(.secondary)
            GroupBox {
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Encrypted export file").appFont(.callout, weight: .medium)
                        Text("A .cryptomako-vault file. You'll be asked for its export passphrase.")
                            .appFont(.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Choose File…") {
                        if model.importVaultFromFile() { dismiss() }
                    }
                }
                .padding(6)
            }
            GroupBox {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Or paste a share string").appFont(.callout, weight: .medium)
                    Text("Starts with \(VaultSharePayload.prefix). A share string isn't encrypted.")
                        .appFont(.caption).foregroundStyle(.secondary)
                    TextEditor(text: $pasted)
                        .font(.system(.caption, design: .monospaced))
                        .frame(height: 70)
                        .border(Color.secondary.opacity(0.3))
                    HStack {
                        Button("Paste from Clipboard") {
                            if let s = NSPasteboard.general.string(forType: .string) { pasted = s }
                        }
                        Spacer()
                        Button("Import") { importPasted() }
                            .disabled(pasted.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                }
                .padding(6)
            }
            if let error {
                Text(error).foregroundStyle(.red).appFont(.caption)
                    .fixedSize(horizontal: false, vertical: true)
            }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                    .keyboardShortcut(.cancelAction)
            }
        }
        .padding(20)
        .frame(width: 480)
    }

    private func importPasted() {
        error = nil
        do {
            let share = try VaultSharePayload.decode(pasted)
            let (vault, notes) = try model.addImportedVault(share.exportPayload())
            pasted = ""
            dismiss()
            VaultAppModel.showImportSuccess(vault: vault, notes: notes)
        } catch {
            self.error = error.localizedDescription + " Nothing was imported."
        }
    }
}
