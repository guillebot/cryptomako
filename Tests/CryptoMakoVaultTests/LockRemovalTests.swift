import CryptoMakoShared
import XCTest

/// Records the order of steps the coordinator takes, with scripted answers.
private actor Script {
    var events: [String] = []
    var pendingSequence: [Int]
    var choices: [LockRemovalChoice]
    var removeError: Error?
    var preserved: URL?

    init(pending: [Int], choices: [LockRemovalChoice] = [], removeError: Error? = nil, preserved: URL? = nil) {
        pendingSequence = pending
        self.choices = choices
        self.removeError = removeError
        self.preserved = preserved
    }

    func log(_ e: String) { events.append(e) }
    func nextPending() -> Int {
        events.append("wait")
        return pendingSequence.isEmpty ? 0 : pendingSequence.removeFirst()
    }
    func nextChoice(_ n: Int) -> LockRemovalChoice {
        events.append("ask(\(n))")
        return choices.isEmpty ? .cancelLock : choices.removeFirst()
    }
    func remove() throws -> URL? {
        events.append("remove")
        if let removeError { throw removeError }
        return preserved
    }
}

private struct Boom: LocalizedError { var errorDescription: String? { "domain busy" } }

final class LockRemovalTests: XCTestCase {
    private func coordinator(_ s: Script) -> LockRemovalCoordinator {
        LockRemovalCoordinator(
            waitForPendingUploads: { await s.nextPending() },
            askWhenPending: { await s.nextChoice($0) },
            lockSession: { await s.log("lock") },
            removeDomain: { try await s.remove() },
            clearCaches: { await s.log("clear") }
        )
    }

    func testNothingPendingLocksThenRemovesThenClears() async {
        let s = Script(pending: [0])
        let outcome = await coordinator(s).run()
        XCTAssertEqual(outcome, .removed(preservedAt: nil))
        let events = await s.events
        XCTAssertEqual(events, ["wait", "lock", "remove", "clear"])
    }

    func testPendingAsksAndWaitLoopsUntilDrained() async {
        let s = Script(pending: [3, 1, 0], choices: [.wait, .wait])
        let outcome = await coordinator(s).run()
        XCTAssertEqual(outcome, .removed(preservedAt: nil))
        let events = await s.events
        XCTAssertEqual(events, ["wait", "ask(3)", "wait", "ask(1)", "wait", "lock", "remove", "clear"])
    }

    func testCancelLockTouchesNothing() async {
        let s = Script(pending: [2], choices: [.cancelLock])
        let outcome = await coordinator(s).run()
        XCTAssertEqual(outcome, .cancelled)
        let events = await s.events
        XCTAssertEqual(events, ["wait", "ask(2)"], "no lock, no removal, no cache clearing")
    }

    func testLockKeepingOnMacNeverRemoves() async {
        let s = Script(pending: [1], choices: [.lockKeepingOnMac])
        let outcome = await coordinator(s).run()
        XCTAssertEqual(outcome, .lockedKeepingOnMac)
        let events = await s.events
        XCTAssertEqual(events, ["wait", "ask(1)", "lock"])
    }

    func testRemovalFailureKeepsCachesAndReports() async {
        let s = Script(pending: [0], removeError: Boom())
        let outcome = await coordinator(s).run()
        XCTAssertEqual(outcome, .lockedRemovalFailed("domain busy"))
        let events = await s.events
        XCTAssertEqual(events, ["wait", "lock", "remove"])
    }

    func testPreservedDataIsReported() async {
        let url = URL(fileURLWithPath: "/tmp/preserved")
        let s = Script(pending: [0], preserved: url)
        let outcome = await coordinator(s).run()
        XCTAssertEqual(outcome, .removed(preservedAt: url))
    }

    func testLaunchPolicy() {
        XCTAssertTrue(LockRemovalLaunchPolicy.shouldRemoveDomainAtLaunch(removeFromMacWhenLocked: true, willAutoUnlock: false, domainRegistered: true))
        XCTAssertFalse(LockRemovalLaunchPolicy.shouldRemoveDomainAtLaunch(removeFromMacWhenLocked: false, willAutoUnlock: false, domainRegistered: true))
        XCTAssertFalse(LockRemovalLaunchPolicy.shouldRemoveDomainAtLaunch(removeFromMacWhenLocked: true, willAutoUnlock: true, domainRegistered: true))
        XCTAssertFalse(LockRemovalLaunchPolicy.shouldRemoveDomainAtLaunch(removeFromMacWhenLocked: true, willAutoUnlock: false, domainRegistered: false))
    }

    func testQuitPolicy() {
        XCTAssertTrue(LockRemovalLaunchPolicy.shouldLockAtQuit(removeFromMacWhenLocked: true, isUnlocked: true, domainRegistered: true))
        XCTAssertTrue(LockRemovalLaunchPolicy.shouldLockAtQuit(removeFromMacWhenLocked: true, isUnlocked: false, domainRegistered: true))
        XCTAssertFalse(LockRemovalLaunchPolicy.shouldLockAtQuit(removeFromMacWhenLocked: true, isUnlocked: false, domainRegistered: false))
        XCTAssertFalse(LockRemovalLaunchPolicy.shouldLockAtQuit(removeFromMacWhenLocked: false, isUnlocked: true, domainRegistered: true))
    }

    func testPreservedUserDataHasContent() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("cm-preserved-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        XCTAssertFalse(PreservedUserData.hasContent(at: nil))
        XCTAssertFalse(PreservedUserData.hasContent(at: dir))
        try Data().write(to: dir.appendingPathComponent(".DS_Store"))
        XCTAssertFalse(PreservedUserData.hasContent(at: dir))
        try Data("x".utf8).write(to: dir.appendingPathComponent("notes.txt"))
        XCTAssertTrue(PreservedUserData.hasContent(at: dir))
    }

    func testProfileSettingDefaultsOffAndRoundTrips() throws {
        let profile = VaultProfile(id: "v1", name: "Family", settings: VaultSettings())
        XCTAssertFalse(profile.removeFromMacWhenLocked)

        var on = profile
        on.removeFromMacWhenLocked = true
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        let data = try encoder.encode(on)
        XCTAssertEqual(try decoder.decode(VaultProfile.self, from: data), on)

        // vaults.json from 1.2.2 and earlier has no key: stays off.
        var json = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        json.removeValue(forKey: "removeFromMacWhenLocked")
        let old = try JSONSerialization.data(withJSONObject: json)
        XCTAssertFalse(try decoder.decode(VaultProfile.self, from: old).removeFromMacWhenLocked)
    }

    func testFinderCacheFilesExcludeLockAndBackupState() {
        let files = VaultStateFiles(suffix: "v1", directory: URL(fileURLWithPath: "/tmp/group"))
        let names = files.finderCacheFiles.map(\.lastPathComponent)
        XCTAssertEqual(Set(names), ["capability-refresh-v2-v1.json", "capability-refresh-items-v1.json", "fileprovider-remote-changes-v1.json"])
    }
}
