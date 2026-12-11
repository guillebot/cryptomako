import ArgumentParser
import Foundation
import CryptoMakoS3
import CryptoMakoShared
import CryptoMakoVault

@main
struct CryptoMako: AsyncParsableCommand {
    static let configuration = CommandConfiguration(
        commandName: "cryptomako",
        abstract: "Unlock and browse Cryptomator format-8 vaults stored on S3.",
        subcommands: [Unlock.self, Ls.self, Cat.self, Get.self, Stat.self, Vaults.self, Create.self, Fixture.self]
    )
}

struct ConnectionOptions: ParsableArguments {
    @Option(help: "S3 API URL (no bucket in the path).")
    var endpoint: String?

    @Option(help: "AWS region (MinIO: us-east-1).")
    var region: String?

    @Option(help: "Bucket name.")
    var bucket: String?

    @Option(help: "Vault prefix inside the bucket.")
    var prefix: String?

    @Option(name: .customLong("access-key"), help: "Access key id.")
    var accessKey: String?

    @Option(name: .customLong("secret-key-env"), help: "Env var holding the secret key.")
    var secretKeyEnv: String = "CRYPTOMAKO_SECRET_KEY"

    @Option(name: .customLong("password-env"), help: "Env var holding the vault password.")
    var passwordEnv: String = "CRYPTOMAKO_PASSWORD"

    @Option(help: "JSON config path without secrets.")
    var config: String?

    @Flag(name: .customLong("virtual-hosted"), help: "Use virtual-hosted-style S3 URLs (default is path-style).")
    var virtualHosted = false

    @Option(name: .customLong("local"), help: "Unlock a vault directory on disk instead of S3.")
    var local: String?

    @Option(name: .customLong("vault"), help: "Vault profile name or id (see `cryptomako vaults list`). Default: the chosen default vault.")
    var vault: String?

    /// True when the flags fully describe a connection on their own (old single-vault usage).
    var hasExplicitConnection: Bool {
        local != nil || config != nil || endpoint != nil
    }
}

struct ResolvedConnection {
    var sessionConfig: ConnectionConfig
    var location: VaultLocation
}

enum CLIError: Error, LocalizedError {
    case missing(String)
    case message(String)

    var errorDescription: String? {
        switch self {
        case .missing(let name):
            return "missing \(name)"
        case .message(let text):
            return text
        }
    }

    init(_ error: ConnectionConfigError) {
        switch error {
        case .missing(let name):
            self = .missing(name)
        case .invalid(let message):
            self = .message(message)
        }
    }
}

func resolveConnection(_ opts: ConnectionOptions) throws -> ResolvedConnection {
    if let request = try profileRequest(opts) {
        let config = try ConnectionConfigLoader.resolve(request)
        let location = VaultLocation(endpoint: config.endpoint, region: config.region, bucket: config.bucket, prefix: config.prefix, accessKey: config.accessKey)
        return ResolvedConnection(sessionConfig: config, location: location)
    }
    let config = try ConnectionConfigLoader.resolve(
        ConnectionRequest(
            localPath: opts.local,
            configURL: opts.config.map { URL(fileURLWithPath: $0) },
            endpoint: opts.endpoint,
            region: opts.region,
            bucket: opts.bucket,
            prefix: opts.prefix,
            accessKey: opts.accessKey,
            passwordEnv: opts.passwordEnv,
            secretKeyEnv: opts.secretKeyEnv,
            virtualHosted: opts.virtualHosted
        )
    )
    let location = VaultLocation(
        endpoint: config.endpoint,
        region: config.region,
        bucket: config.bucket,
        prefix: config.prefix,
        accessKey: config.accessKey
    )
    return ResolvedConnection(sessionConfig: config, location: location)
}

/// Connection from a vault profile (`--vault`, or the default vault when no
/// explicit connection flags are given). nil = old single-vault resolution.
func profileRequest(_ opts: ConnectionOptions) throws -> ConnectionRequest? {
    if opts.hasExplicitConnection && opts.vault == nil { return nil }
    let store = try CLIVaults.loadOrMigrate()
    let profile: VaultProfile
    if let q = opts.vault {
        profile = try CLIVaults.find(q, in: store)
    } else if let d = CLIVaults.defaultProfile(in: store) {
        profile = d
    } else {
        return nil
    }
    let settings = CLIVaults.settings(for: profile)
    let passwordEnv = CLIVaults.envVar(opts.passwordEnv, for: profile)
    let secretEnv = CLIVaults.envVar(opts.secretKeyEnv, for: profile)
    if settings.isLocal {
        return ConnectionRequest(localPath: settings.localVaultPath, passwordEnv: passwordEnv, secretKeyEnv: secretEnv)
    }
    return ConnectionRequest(
        // Profile values only: never merge in poc.json for a named vault.
        configURL: URL(fileURLWithPath: "/var/empty/cryptomako-no-config.json"),
        endpoint: opts.endpoint ?? settings.endpoint,
        region: opts.region ?? settings.region,
        bucket: opts.bucket ?? settings.bucket,
        prefix: opts.prefix ?? settings.prefix,
        accessKey: opts.accessKey ?? settings.accessKey,
        passwordEnv: passwordEnv,
        secretKeyEnv: secretEnv,
        virtualHosted: opts.virtualHosted
    )
}

struct OpenedVault {
    var session: VaultSession
    var shutdown: () async -> Void
}

func openSession(_ opts: ConnectionOptions) async throws -> OpenedVault {
    let conn: ResolvedConnection
    do {
        conn = try resolveConnection(opts)
    } catch let error as ConnectionConfigError {
        throw CLIError(error)
    }
    let config = conn.sessionConfig
    let store: any ObjectStore
    if let root = config.localRoot {
        store = DirectoryObjectStore(root: root)
    } else {
        let netPrefs = AppPreferences.load()
        let proxyPassword = try? CredentialStore.readSharedOrLocal(
            account: AppIdentifiers.proxyPasswordAccount
        )
        store = try S3ObjectStore(
            settings: S3Settings(
                endpoint: config.endpoint,
                region: config.region,
                bucket: config.bucket,
                accessKey: config.accessKey,
                secretKey: config.secretKey,
                pathStyle: config.pathStyle
            ),
            configureSession: { netPrefs.applyProxy(to: $0, password: proxyPassword) }
        )
    }
    let session = try await VaultSession.unlock(
        location: conn.location,
        passphrase: config.passphrase,
        store: store
    )
    return OpenedVault(
        session: session,
        shutdown: {
            if let s3 = store as? S3ObjectStore {
                try? await s3.shutdown()
            }
        }
    )
}

struct Unlock: AsyncParsableCommand {
    static let configuration = CommandConfiguration(abstract: "Unlock a vault and print format metadata.")

    @OptionGroup var connection: ConnectionOptions

    func run() async throws {
        let opened = try await openSession(connection)
        defer { Task { await opened.shutdown() } }
        let root = opened.session.rootCipherPrefix
        print("format=\(opened.session.config.format) combo=\(opened.session.config.cipherCombo) root=\(root)")
        if let jti = opened.session.config.jti {
            print("jti=\(jti)")
        }
    }
}

struct Ls: AsyncParsableCommand {
    static let configuration = CommandConfiguration(abstract: "List cleartext names in the vault.")

    @OptionGroup var connection: ConnectionOptions

    @Option(name: .customLong("path"), help: "Cleartext path (default /).")
    var path: String = "/"

    @Flag(name: [.customShort("R"), .long], help: "Recurse into directories.")
    var recursive = false

    func run() async throws {
        let opened = try await openSession(connection)
        defer { Task { await opened.shutdown() } }
        if recursive {
            let rows = try await opened.session.listRecursive(at: path)
            for (p, node) in rows {
                let suffix = node.kind == .directory ? "/" : ""
                print("\(p)\(suffix)")
            }
        } else {
            let dirId = try await dirId(for: path, session: opened.session)
            let nodes = try await opened.session.list(dirId: dirId)
            for node in nodes {
                let suffix = node.kind == .directory ? "/" : (node.kind == .symlink ? " ->" : "")
                print("\(node.cleartextName)\(suffix)")
            }
        }
    }

    private func dirId(for path: String, session: VaultSession) async throws -> String {
        let parts = path.split(separator: "/").map(String.init)
        var dirId = ""
        for part in parts {
            let nodes = try await session.list(dirId: dirId)
            guard let match = nodes.first(where: { $0.cleartextName == part && $0.kind == .directory }),
                  let child = match.dirId
            else {
                throw CLIError.message("path not found: \(path)")
            }
            dirId = child
        }
        return dirId
    }
}

struct Cat: AsyncParsableCommand {
    static let configuration = CommandConfiguration(abstract: "Decrypt a file and write plaintext to stdout.")

    @OptionGroup var connection: ConnectionOptions

    @Argument(help: "Cleartext path inside the vault.")
    var path: String

    func run() async throws {
        let opened = try await openSession(connection)
        defer { Task { await opened.shutdown() } }
        let data = try await opened.session.cat(cleartextPath: path)
        try FileHandle.standardOutput.write(contentsOf: data)
    }
}

struct Get: AsyncParsableCommand {
    static let configuration = CommandConfiguration(abstract: "Decrypt a file to a destination path (File Provider analog).")

    @OptionGroup var connection: ConnectionOptions

    @Argument(help: "Cleartext path inside the vault.")
    var path: String

    @Option(name: .shortAndLong, help: "Destination file.")
    var output: String

    func run() async throws {
        let opened = try await openSession(connection)
        defer { Task { await opened.shutdown() } }
        let node = try await opened.session.resolveFile(cleartextPath: path)
        let dest = URL(fileURLWithPath: output)
        try await opened.session.fetch(node: node, to: dest)
        FileHandle.standardError.write(Data("wrote \(dest.path)\n".utf8))
    }
}

struct Stat: AsyncParsableCommand {
    static let configuration = CommandConfiguration(abstract: "Print kind, size, item id, and ciphertext key for a path.")

    @OptionGroup var connection: ConnectionOptions

    @Argument(help: "Cleartext path inside the vault.")
    var path: String

    func run() async throws {
        let opened = try await openSession(connection)
        defer { Task { await opened.shutdown() } }
        let node = try await opened.session.resolve(cleartextPath: path)
        print("name=\(node.cleartextName)")
        print("kind=\(node.kind.rawValue)")
        print("item=\(ItemIdentifier.of(node).rawValue)")
        if let size = node.size {
            print("ciphertext-bytes=\(size)")
        }
        if let eTag = node.eTag {
            print("etag=\(eTag)")
        }
        print("ciphertext-key=\(node.ciphertextKey)")
    }
}

struct Fixture: AsyncParsableCommand {
    static let configuration = CommandConfiguration(
        abstract: "Write a local format-8 PoC vault under fixtures/ (password file is gitignored)."
    )

    @Option(help: "Directory for ciphertext (default: fixtures/vault next to the package).")
    var output: String?

    @Option(name: .customLong("password-file"), help: "Where to store the generated passphrase.")
    var passwordFile: String?

    func run() async throws {
        let cwd = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
        let vaultURL = URL(fileURLWithPath: output ?? "fixtures/vault", relativeTo: cwd).absoluteURL
        let passwordURL = URL(fileURLWithPath: passwordFile ?? "fixtures/PASSWORD", relativeTo: cwd).absoluteURL
        let passphrase = VaultFixture.randomPassphrase()
        try FileManager.default.createDirectory(
            at: passwordURL.deletingLastPathComponent(),
            withIntermediateDirectories: true
        )
        try passphrase.write(to: passwordURL, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes(
            [.posixPermissions: 0o600],
            ofItemAtPath: passwordURL.path
        )
        try VaultFixture.create(at: vaultURL, passphrase: passphrase)
        FileHandle.standardError.write(Data("wrote vault to \(vaultURL.path)\n".utf8))
        FileHandle.standardError.write(Data("passphrase in \(passwordURL.path) (mode 600, gitignored)\n".utf8))
        FileHandle.standardError.write(
            Data("test with: cryptomako ls --local \(vaultURL.path) --path / --recursive\n".utf8)
        )
    }
}

// MARK: - Vault profiles

struct Vaults: ParsableCommand {
    static let configuration = CommandConfiguration(
        abstract: "Manage vault profiles (~/.config/cryptomako/vaults.json). Secrets stay in env vars.",
        subcommands: [VaultsList.self, VaultsAdd.self, VaultsRemove.self, VaultsRename.self, VaultsUse.self],
        defaultSubcommand: VaultsList.self
    )
}

private func saveCLIStore(_ store: VaultProfilesStore) throws {
    try store.save(to: CLIVaults.defaultStoreURL)
}

struct VaultsList: ParsableCommand {
    static let configuration = CommandConfiguration(commandName: "list", abstract: "List vaults (* = default).")

    @Flag(name: .customLong("app"), help: "List the macOS app's vaults instead (read-only).")
    var app = false

    func run() throws {
        let store: VaultProfilesStore
        if app {
            guard let s = VaultProfilesStore.load() else { throw CLIError.message("the app has no vaults.json yet") }
            store = s
        } else {
            store = try CLIVaults.loadOrMigrate()
        }
        if store.profiles.isEmpty {
            print("no vaults (add one with: cryptomako vaults add --name … --endpoint … --bucket … --access-key …)")
            return
        }
        let def = CLIVaults.defaultProfile(in: store)?.id
        for p in store.profiles {
            let mark = p.id == def ? "*" : " "
            let settings = app ? p.settings : CLIVaults.settings(for: p)
            var shown = p
            shown.settings = settings
            print("\(mark) \(p.name)\t\(shown.locationSummary)\tid=\(p.id)\tpassword env: \(CLIVaults.envName("CRYPTOMAKO_PASSWORD", for: p)) or CRYPTOMAKO_PASSWORD")
        }
    }
}

struct VaultsAdd: ParsableCommand {
    static let configuration = CommandConfiguration(commandName: "add", abstract: "Add a vault profile (name defaults to the bucket).")

    @Option(help: "Name (1–40 chars: letters, digits, spaces, - _ . ( ); default: bucket name).")
    var name: String?
    @Option(help: "S3 API URL (https).") var endpoint: String?
    @Option(help: "Region.") var region: String = "us-east-1"
    @Option(help: "Bucket.") var bucket: String?
    @Option(help: "Vault prefix inside the bucket.") var prefix: String = ""
    @Option(name: .customLong("access-key"), help: "Access key id.") var accessKey: String?
    @Option(name: .customLong("local"), help: "Local vault directory instead of S3.") var local: String?
    @Flag(name: .customLong("default"), help: "Make it the default vault.") var makeDefault = false

    func run() throws {
        var settings = VaultSettings()
        if let local {
            settings.storageMode = .local
            settings.localVaultPath = URL(fileURLWithPath: local).standardizedFileURL.path
        } else {
            guard let endpoint, let bucket, let accessKey else {
                throw CLIError.message("need --endpoint, --bucket and --access-key (or --local)")
            }
            settings.endpoint = endpoint
            settings.region = region
            settings.bucket = bucket
            settings.prefix = prefix
            settings.accessKey = accessKey
            if let problem = settings.s3EndpointProblem { throw CLIError.message(problem) }
        }
        var store = try CLIVaults.loadOrMigrate()
        let p = try CLIVaults.add(name: name, settings: settings, to: &store)
        if makeDefault { store.defaultVaultID = p.id }
        try saveCLIStore(store)
        print("added \(p.name) (id \(p.id)); password from \(CLIVaults.envName("CRYPTOMAKO_PASSWORD", for: p)) or CRYPTOMAKO_PASSWORD")
    }
}

struct VaultsRemove: ParsableCommand {
    static let configuration = CommandConfiguration(commandName: "remove", abstract: "Forget a vault profile (nothing is deleted from the bucket).")
    @Argument(help: "Vault name or id.") var vault: String
    func run() throws {
        var store = try CLIVaults.loadOrMigrate()
        let p = try CLIVaults.remove(vault, from: &store)
        try saveCLIStore(store)
        print("removed \(p.name) (the bucket is untouched)")
    }
}

struct VaultsRename: ParsableCommand {
    static let configuration = CommandConfiguration(commandName: "rename", abstract: "Rename a vault profile.")
    @Argument(help: "Vault name or id.") var vault: String
    @Argument(help: "New name.") var newName: String
    func run() throws {
        var store = try CLIVaults.loadOrMigrate()
        try CLIVaults.rename(vault, to: newName, in: &store)
        try saveCLIStore(store)
        print("renamed to \(VaultFinderName.normalize(newName))")
    }
}

struct VaultsUse: ParsableCommand {
    static let configuration = CommandConfiguration(commandName: "use", abstract: "Choose the default vault for ls/cat/get/… .")
    @Argument(help: "Vault name or id.") var vault: String
    func run() throws {
        var store = try CLIVaults.loadOrMigrate()
        try CLIVaults.use(vault, in: &store)
        try saveCLIStore(store)
        print("default vault: \(try CLIVaults.find(vault, in: store).name)")
    }
}

// MARK: - Create a new vault

struct Create: AsyncParsableCommand {
    static let configuration = CommandConfiguration(
        abstract: "Create a new Cryptomator format-8 vault in an empty bucket/prefix (refuses if any vault file exists)."
    )

    @OptionGroup var connection: ConnectionOptions

    @Option(name: .customLong("add-as"), help: "Also add it as a vault profile with this name.")
    var addAs: String?

    func run() async throws {
        let conn: ResolvedConnection
        do { conn = try resolveConnection(connection) } catch let e as ConnectionConfigError { throw CLIError(e) }
        let config = conn.sessionConfig
        if let p = VaultCreator.passwordProblem(config.passphrase, confirm: config.passphrase) { throw CLIError.message(p) }
        let store: any ObjectStore
        if let root = config.localRoot {
            store = DirectoryObjectStore(root: root)
        } else {
            store = try S3ObjectStore(settings: S3Settings(
                endpoint: config.endpoint, region: config.region, bucket: config.bucket,
                accessKey: config.accessKey, secretKey: config.secretKey, pathStyle: config.pathStyle
            ))
        }
        defer { if let s3 = store as? S3ObjectStore { Task { try? await s3.shutdown() } } }
        let session: VaultSession
        do {
            session = try await VaultCreator.create(store: store, location: conn.location, passphrase: config.passphrase)
        } catch let error as VaultCreator.CreateError {
            throw error
        } catch {
            throw CLIError.message(S3ErrorExplainer.humanReadable(error, bucket: config.localRoot == nil ? config.bucket : nil))
        }
        print("created format-8 vault jti=\(session.config.jti ?? "?") root=\(session.rootCipherPrefix)")
        FileHandle.standardError.write(Data("The password can't be recovered. Keep it in a password manager and back up masterkey.cryptomator + vault.cryptomator.\n".utf8))
        if let addAs {
            var settings = VaultSettings()
            if let root = config.localRoot {
                settings.storageMode = .local
                settings.localVaultPath = root.path
            } else {
                settings.endpoint = config.endpoint.absoluteString
                settings.region = config.region
                settings.bucket = config.bucket
                settings.prefix = config.prefix
                settings.accessKey = config.accessKey
            }
            var profiles = try CLIVaults.loadOrMigrate()
            let p = try CLIVaults.add(name: addAs, settings: settings, to: &profiles)
            try saveCLIStore(profiles)
            print("added profile \(p.name)")
        }
    }
}
