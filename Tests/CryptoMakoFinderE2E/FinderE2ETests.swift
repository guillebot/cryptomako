import AppKit
import CryptoMakoS3
import CryptoMakoShared
import CryptoMakoVault
import FileProvider
import XCTest

/// Opt-in end-to-end tests of the Finder integration, driven through FileManager in
/// ~/Library/CloudStorage and fileproviderctl. Run with scripts/finder-e2e.sh.
/// Skipped unless CRYPTOMAKO_E2E=1.
///
/// Safety:
/// - uses its own vault profile (name "CryptoMako-E2E-<run>") in the app-group vaults.json,
///   appended without changing existing profiles, and removes only that profile afterwards;
/// - the domain identifier is the test vault's cryptomako.<jti>. The extension only serves a
///   domain whose identifier is cryptomako.<jti> of the vault behind it, so a literal
///   "CryptoMako-E2E-..." identifier could never be served. The E2E name is the display name
///   and the profile name, and the domain is refused if its jti belongs to an existing profile;
/// - never removes, re-adds or renames any other domain.
final class FinderE2ETests: XCTestCase {
    static let env = ProcessInfo.processInfo.environment

    struct Ctx {
        var endpoint: URL
        var bucket: String
        var accessKey: String
        var secretKey: String
        var runID: String
        var stateDir: URL
        var name: String { "CryptoMako-E2E-\(runID)" }
    }

    var ctx: Ctx!
    var profileID: String!
    var domainID: String!
    var root: URL!
    let password = "e2e vault password"
    var domainsBefore: Set<String> = []

    override func setUp() async throws {
        try XCTSkipUnless(Self.env["CRYPTOMAKO_E2E"] == "1", "opt-in: set CRYPTOMAKO_E2E=1")
        continueAfterFailure = false
        let e = Self.env
        ctx = Ctx(
            endpoint: URL(string: try XCTUnwrap(e["CRYPTOMAKO_E2E_ENDPOINT"]))!,
            bucket: try XCTUnwrap(e["CRYPTOMAKO_E2E_BUCKET"]),
            accessKey: try XCTUnwrap(e["CRYPTOMAKO_E2E_ACCESS_KEY"]),
            secretKey: try XCTUnwrap(e["CRYPTOMAKO_E2E_SECRET_KEY"]),
            runID: e["CRYPTOMAKO_E2E_RUN_ID"] ?? UUID().uuidString,
            stateDir: URL(fileURLWithPath: e["CRYPTOMAKO_E2E_STATE_DIR"] ?? NSTemporaryDirectory())
        )
        XCTAssertTrue(ctx.bucket.hasPrefix("cryptomako-e2e-"), "only throwaway e2e buckets")
        domainsBefore = await Self.domainIDs()
    }

    override func tearDown() async throws {
        guard ctx != nil, profileID != nil else { return }
        await cleanupTestDomain()
    }

    // MARK: helpers

    static func domainIDs() async -> Set<String> {
        let domains = (try? await NSFileProviderManager.domains()) ?? []
        return Set(domains.map { $0.identifier.rawValue })
    }

    func store() -> S3ObjectStore {
        try! S3ObjectStore(settings: S3Settings(endpoint: ctx.endpoint, region: "us-east-1", bucket: ctx.bucket,
                                                accessKey: ctx.accessKey, secretKey: ctx.secretKey, pathStyle: true))
    }

    func location() -> VaultLocation {
        VaultLocation(endpoint: ctx.endpoint, region: "us-east-1", bucket: ctx.bucket, prefix: "", accessKey: ctx.accessKey)
    }

    var groupDir: URL { VaultStateFiles.appGroupDirectory! }
    var vaultsURL: URL { groupDir.appendingPathComponent("vaults.json") }

    func profiles() throws -> [[String: Any]] {
        let obj = try JSONSerialization.jsonObject(with: Data(contentsOf: vaultsURL)) as! [String: Any]
        return obj["profiles"] as! [[String: Any]]
    }

    func writeProfiles(_ mutate: (inout [[String: Any]]) -> Void) throws {
        var obj = try JSONSerialization.jsonObject(with: Data(contentsOf: vaultsURL)) as! [String: Any]
        var ps = obj["profiles"] as! [[String: Any]]
        mutate(&ps)
        obj["profiles"] = ps
        try JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys]).write(to: vaultsURL, options: .atomic)
    }

    func cloudRoot(displayName: String) -> URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/CloudStorage")
            .appendingPathComponent(VaultFinderName.cloudStorageFolderName(displayName))
    }

    @discardableResult
    func waitFor(_ what: String, timeout: TimeInterval = 60, _ cond: () -> Bool) -> Bool {
        let end = Date().addingTimeInterval(timeout)
        while Date() < end {
            if cond() { return true }
            RunLoop.current.run(until: Date().addingTimeInterval(0.5))
        }
        XCTFail("timed out waiting for \(what)")
        return false
    }

    func listing(_ url: URL) -> [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: url.path)) ?? []).filter { $0 != ".DS_Store" && $0 != ".Trash" }.sorted()
    }

    func shell(_ launchPath: String, _ args: [String]) -> String {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: launchPath)
        p.arguments = args
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = pipe
        try? p.run()
        p.waitUntilExit()
        return String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
    }

    func remoteSession() async throws -> VaultSession {
        try await VaultSession.unlock(location: location(), passphrase: password, store: store())
    }

    // MARK: setup / cleanup

    func createThrowawayVaultAndDomain(displayName: String? = nil) async throws {
        _ = try await VaultCreator.create(store: store(), location: location(), passphrase: password)
        let session = try await remoteSession()
        let jti = try XCTUnwrap(session.config.jti)
        domainID = AppIdentifiers.domainIdentifier(jti: jti)
        let claimed = try profiles().contains { ($0["domainIdentifier"] as? String) == domainID }
        XCTAssertFalse(claimed, "test vault jti must not belong to an existing vault")
        XCTAssertFalse(domainsBefore.contains(domainID!), "test domain must not already exist")
        try domainID.write(to: ctx.stateDir.appendingPathComponent("domain-id"), atomically: true, encoding: .utf8)

        profileID = "E2E-" + UUID().uuidString
        let shown = displayName ?? ctx.name
        let profile: [String: Any] = [
            "id": profileID!,
            "name": ctx.name,
            "finderName": shown,
            "domainIdentifier": domainID!,
            "usesLegacyStorage": false,
            "removeFromMacWhenLocked": false,
            "addedAt": ISO8601DateFormatter().string(from: Date()),
            "settings": [
                "endpoint": ctx.endpoint.absoluteString, "region": "us-east-1", "bucket": ctx.bucket,
                "prefix": "", "accessKey": ctx.accessKey, "storageMode": "s3",
            ],
        ]
        try writeProfiles { $0.append(profile) }
        let files = VaultStateFiles(suffix: profileID, directory: groupDir)
        try CredentialStore.saveSharedOrLocal(ctx.secretKey, account: files.secretKeyAccount)
        try CredentialStore.saveSharedOrLocal(password, account: files.passwordAccount)
        _ = VaultLockState.markUnlocked(at: files.lockState)

        let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(domainID), displayName: shown)
        try await NSFileProviderManager.add(domain)
        root = cloudRoot(displayName: shown)
        waitFor("CloudStorage folder \(root.lastPathComponent)", timeout: 90) {
            FileManager.default.fileExists(atPath: self.root.path)
        }
    }

    func cleanupTestDomain() async {
        if let domainID {
            let domains = (try? await NSFileProviderManager.domains()) ?? []
            if let d = domains.first(where: { $0.identifier.rawValue == domainID }), d.displayName.contains("E2E") {
                try? await NSFileProviderManager.remove(d)
            }
        }
        if let profileID {
            let files = VaultStateFiles(suffix: profileID, directory: groupDir)
            CredentialStore.delete(account: files.secretKeyAccount, useAccessGroup: true)
            CredentialStore.delete(account: files.passwordAccount, useAccessGroup: true)
            try? writeProfiles { ps in ps.removeAll { ($0["id"] as? String) == profileID } }
            for f in (try? FileManager.default.contentsOfDirectory(atPath: groupDir.path)) ?? [] where f.contains(profileID) {
                try? FileManager.default.removeItem(at: groupDir.appendingPathComponent(f))
            }
        }
        let after = await Self.domainIDs()
        XCTAssertTrue(domainsBefore.subtracting(after).isEmpty, "a pre-existing domain disappeared")
    }

    // MARK: tests

    func testFinderEndToEnd() async throws {
        try await createThrowawayVaultAndDomain()
        let fm = FileManager.default
        let session = try await remoteSession()

        // Pre-create a remote folder that Finder will be asked to create (already-exists link case).
        let remoteBackups = try await session.createDirectory(parentDirId: "", cleartextName: "Backups")
        _ = try await session.createDirectory(parentDirId: remoteBackups.dirId!, cleartextName: "MONSTER")

        // Nested listing
        let a = root.appendingPathComponent("A")
        try fm.createDirectory(at: a.appendingPathComponent("B/C"), withIntermediateDirectories: true)
        try "hello".write(to: a.appendingPathComponent("B/C/leaf.txt"), atomically: true, encoding: .utf8)
        waitFor("nested upload") {
            let kids = (try? self.listRemote(session, path: ["A", "B", "C"])) ?? []
            return kids.contains("leaf.txt")
        }
        XCTAssertEqual(listing(a.appendingPathComponent("B/C")), ["leaf.txt"])

        // Create, rename, move, delete files and folders
        try "one".write(to: root.appendingPathComponent("one.txt"), atomically: true, encoding: .utf8)
        try fm.createDirectory(at: root.appendingPathComponent("Folder1"), withIntermediateDirectories: false)
        waitFor("create visible remotely") {
            let r = (try? self.listRemote(session, path: [])) ?? []
            return r.contains("one.txt") && r.contains("Folder1")
        }
        try fm.moveItem(at: root.appendingPathComponent("one.txt"), to: root.appendingPathComponent("two.txt"))
        try fm.moveItem(at: root.appendingPathComponent("Folder1"), to: root.appendingPathComponent("Folder2"))
        waitFor("rename visible remotely") {
            let r = (try? self.listRemote(session, path: [])) ?? []
            return r.contains("two.txt") && r.contains("Folder2") && !r.contains("one.txt") && !r.contains("Folder1")
        }
        try fm.moveItem(at: root.appendingPathComponent("two.txt"), to: a.appendingPathComponent("two.txt"))
        try fm.moveItem(at: root.appendingPathComponent("Folder2"), to: a.appendingPathComponent("Folder2"))
        waitFor("move visible remotely") {
            let r = (try? self.listRemote(session, path: ["A"])) ?? []
            return r.contains("two.txt") && r.contains("Folder2")
        }
        XCTAssertEqual(try String(contentsOf: a.appendingPathComponent("two.txt"), encoding: .utf8), "one")
        try fm.removeItem(at: a.appendingPathComponent("two.txt"))
        try fm.removeItem(at: a.appendingPathComponent("Folder2"))
        waitFor("delete visible remotely") {
            let r = (try? self.listRemote(session, path: ["A"])) ?? []
            return !r.contains("two.txt") && !r.contains("Folder2")
        }

        // Remote change picked up without restart
        _ = try await session.createDirectory(parentDirId: "", cleartextName: "remote-new")
        let rf = fm.temporaryDirectory.appendingPathComponent("e2e-remote.txt")
        try "from remote".write(to: rf, atomically: true, encoding: .utf8)
        _ = try await session.createOrOverwriteFile(parentDirId: "", cleartextName: "remote.txt", contentsURL: rf, condition: .ifNoneMatch)
        _ = shell("/usr/bin/fileproviderctl", ["signal", "net.gschimmel.cryptomako.FileProvider"])
        waitFor("remote change in Finder", timeout: 180) {
            let l = self.listing(self.root)
            return l.contains("remote-new") && l.contains("remote.txt")
        }

        // Already-exists link case: the remote folder Backups exists before Finder lists it.
        waitFor("Backups listed", timeout: 120) { self.listing(self.root).contains("Backups") }
        waitFor("Backups children enumerate", timeout: 120) {
            self.listing(self.root.appendingPathComponent("Backups")).contains("MONSTER")
        }
        try fm.createDirectory(at: root.appendingPathComponent("Backups/local-child"), withIntermediateDirectories: false)
        waitFor("write inside linked folder") {
            ((try? self.listRemote(session, path: ["Backups"])) ?? []).contains("local-child")
        }

        // Lock / unlock with no stuck pending items
        let files = VaultStateFiles(suffix: profileID, directory: groupDir)
        VaultLockState.markLocked(at: files.lockState)
        _ = VaultLockState.markUnlocked(at: files.lockState)
        try "after unlock".write(to: root.appendingPathComponent("after-unlock.txt"), atomically: true, encoding: .utf8)
        waitFor("upload after unlock", timeout: 120) {
            ((try? self.listRemote(session, path: [])) ?? []).contains("after-unlock.txt")
        }
        let dump = shell("/usr/bin/fileproviderctl", ["dump"])
        XCTAssertFalse(dump.contains("import:pending"), "no stuck pending items")

        // Rename in place keeps the identifier
        let renamed = ctx.name + "-renamed"
        try writeProfiles { ps in
            for i in ps.indices where (ps[i]["id"] as? String) == self.profileID { ps[i]["finderName"] = renamed }
        }
        let domains = try await NSFileProviderManager.domains()
        let mine = try XCTUnwrap(domains.first { $0.identifier.rawValue == domainID })
        let inodeBefore = try fm.attributesOfItem(atPath: root.path)[.systemFileNumber] as? Int
        try await NSFileProviderManager.add(NSFileProviderDomain(identifier: mine.identifier, displayName: renamed))
        let newRoot = cloudRoot(displayName: renamed)
        waitFor("renamed CloudStorage folder", timeout: 60) { fm.fileExists(atPath: newRoot.path) }
        let after = try await NSFileProviderManager.domains()
        XCTAssertTrue(after.contains { $0.identifier.rawValue == domainID && $0.displayName == renamed })
        if let inodeBefore, let inodeAfter = try? fm.attributesOfItem(atPath: newRoot.path)[.systemFileNumber] as? Int {
            XCTAssertEqual(inodeBefore, inodeAfter, "rename in place keeps the folder")
        }
        root = newRoot
    }

    func listRemote(_ session: VaultSession, path: [String]) throws -> [String] {
        let sem = DispatchSemaphore(value: 0)
        var result: Result<[String], Error>!
        Task {
            do {
                var dir = ""
                for p in path {
                    guard let n = try await session.list(dirId: dir).first(where: { $0.cleartextName == p && $0.kind == .directory }) else {
                        result = .success([]); sem.signal(); return
                    }
                    dir = n.dirId!
                }
                result = .success(try await session.list(dirId: dir).map(\.cleartextName))
            } catch { result = .failure(error) }
            sem.signal()
        }
        sem.wait()
        return try result.get()
    }
}

/// Used by scripts/finder-e2e.sh at the end, also after a failure: removes only the test domain.
final class FinderE2ECleanupTests: XCTestCase {
    func testRemoveTestDomainIfLeft() async throws {
        let env = ProcessInfo.processInfo.environment
        try XCTSkipUnless(env["CRYPTOMAKO_E2E"] == "1", "opt-in")
        guard let id = env["CRYPTOMAKO_E2E_CLEANUP_DOMAIN"], id.hasPrefix("cryptomako.") else { return }
        let domains = try await NSFileProviderManager.domains()
        guard let d = domains.first(where: { $0.identifier.rawValue == id }) else { return }
        guard d.displayName.contains("CryptoMako-E2E-") else {
            XCTFail("refusing to remove a domain that is not an E2E domain")
            return
        }
        try await NSFileProviderManager.remove(d)
    }
}
