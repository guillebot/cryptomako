import CryptoMakoShared
import XCTest

/// 1.2.9: other devices' changes reach Finder without Lock/Unlock or Refresh Finder.
final class RemoteChangeSyncTests: XCTestCase {
    private let t0 = Date(timeIntervalSince1970: 1_800_000_000)

    func testDiffReportsAddsUpdatesAndDeletes() {
        let known = [
            "f:root/a": RemoteChangeDiff.fileVersion(name: "a.txt", eTag: "e1", size: 10),
            "f:root/b": RemoteChangeDiff.fileVersion(name: "b.txt", eTag: "e1", size: 10),
            "d:/old": RemoteChangeDiff.directoryVersion(name: "MONSTER"),
        ]
        let current = [
            "f:root/a": RemoteChangeDiff.fileVersion(name: "a.txt", eTag: "e1", size: 10),
            "f:root/b": RemoteChangeDiff.fileVersion(name: "b.txt", eTag: "e2", size: 12),
            "d:/new": RemoteChangeDiff.directoryVersion(name: "MONSTER"),
        ]
        let d = RemoteChangeDiff.diff(known: known, current: current)
        XCTAssertEqual(d.upserted, ["d:/new", "f:root/b"])
        XCTAssertEqual(d.deleted, ["d:/old"])
        XCTAssertFalse(d.isEmpty)
    }

    func testDiffIsEmptyWhenNothingChanged() {
        let m = ["f:x/1": RemoteChangeDiff.fileVersion(name: "1", eTag: "e", size: 1)]
        XCTAssertTrue(RemoteChangeDiff.diff(known: m, current: m).isEmpty)
    }

    func testRemoteWipeDeletesEverythingTheSystemHad() {
        let known = ["d:/a": "d|A", "f:/x": "f|e|1|x"]
        let d = RemoteChangeDiff.diff(known: known, current: [:])
        XCTAssertEqual(d.deleted, ["d:/a", "f:/x"])
        XCTAssertTrue(d.upserted.isEmpty)
    }

    func testRenameChangesTheVersion() {
        XCTAssertNotEqual(RemoteChangeDiff.directoryVersion(name: "A"), RemoteChangeDiff.directoryVersion(name: "B"))
        XCTAssertNotEqual(
            RemoteChangeDiff.fileVersion(name: "a", eTag: "e", size: 1),
            RemoteChangeDiff.fileVersion(name: "b", eTag: "e", size: 1)
        )
    }

    func testFirstPollOfAnEmptyRootSeesTheNewFolder() {
        // The case from Dec 16: root listed empty after the wipe, then Windows adds MONSTER.
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "", containerId: "NSFileProviderRootContainerItemIdentifier", children: [:], at: t0)
        let root = ledger.directoriesToPoll().first
        XCTAssertEqual(root?.dirId, "")
        let d = RemoteChangeDiff.diff(known: root?.children ?? [:], current: ["d:/M": "d|MONSTER"])
        XCTAssertEqual(d.upserted, ["d:/M"])
    }

    func testPollOrderRootFirstThenMostRecentlyActive() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "B", containerId: "d:/B", children: [:], at: t0)
        ledger.record(dirId: "A", containerId: "d:/A", children: [:], at: t0.addingTimeInterval(10))
        ledger.record(dirId: "", containerId: "root", children: [:], at: t0)
        ledger.touch(dirId: "B", at: t0.addingTimeInterval(20))
        XCTAssertEqual(ledger.directoriesToPoll().map(\.dirId), ["", "B", "A"])
        XCTAssertEqual(ledger.directoriesToPoll(limit: 2).map(\.dirId), ["", "B"])
    }

    func testTouchOfUnknownFolderIsIgnored() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.touch(dirId: "nope", at: t0)
        XCTAssertTrue(ledger.dirs.isEmpty)
    }

    func testLedgerIsBounded() {
        var ledger = RemoteChangeLedger(epoch: "E")
        for i in 0..<(RemoteChangeLedger.maxDirectories + 20) {
            ledger.record(dirId: "d\(i)", containerId: "d:/d\(i)", children: [:], at: t0.addingTimeInterval(Double(i)))
        }
        XCTAssertEqual(ledger.dirs.count, RemoteChangeLedger.maxDirectories)
        XCTAssertNil(ledger.dirs["d0"], "least recently active folders are forgotten first")
        XCTAssertNotNil(ledger.dirs["d\(RemoteChangeLedger.maxDirectories + 19)"])
    }

    func testForgetDropsDeletedFolders() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "A", containerId: "d:/A", children: [:], at: t0)
        ledger.record(dirId: "B", containerId: "d:A/B", children: [:], at: t0)
        ledger.forget(dirIds: ["A"])
        XCTAssertEqual(Set(ledger.dirs.keys), ["B"])
    }

    func testAnchorKinds() {
        var ledger = RemoteChangeLedger(epoch: "E1")
        ledger.seq = 7
        XCTAssertEqual(ledger.kind(of: ledger.anchor), .current(seq: 7))
        XCTAssertEqual(ledger.kind(of: Data("rs|E0|3".utf8)), .otherEpoch)
        XCTAssertEqual(ledger.kind(of: Data("ws|5".utf8)), .legacy)
        XCTAssertEqual(ledger.kind(of: Data("empty".utf8)), .legacy)
        XCTAssertEqual(ledger.kind(of: Data("rs|garbage".utf8)), .legacy)
    }

    func testLedgerPersistsAndStartsUnseeded() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("rcs-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let files = VaultStateFiles(suffix: "v1", directory: dir)
        XCTAssertNil(RemoteChangeLedger.load(from: files.remoteChanges))
        var ledger = RemoteChangeLedger(epoch: "E")
        XCTAssertFalse(ledger.seeded, "an upgrade from <= 1.2.8 must re-import once")
        ledger.seeded = true
        ledger.seq = 3
        ledger.record(dirId: "", containerId: "root", children: ["f:/a": "f|e|1|a"], at: t0)
        ledger.save(to: files.remoteChanges)
        let back = try XCTUnwrap(RemoteChangeLedger.load(from: files.remoteChanges))
        XCTAssertEqual(back, ledger)
        XCTAssertTrue(files.finderCacheFiles.contains(files.remoteChanges!), "cleared with the other Finder caches")
        XCTAssertTrue(files.allFiles.contains(files.remoteChanges!), "removed with the vault")
    }

    func testPollPolicy() {
        var p = RemotePollPolicy()
        XCTAssertEqual(p.interval, 30)
        p.note(.unchanged)
        XCTAssertEqual(p.interval, 30)
        p.note(.unchanged)
        XCTAssertEqual(p.interval, 60, "idle stretches to 60 s, never more")
        p.note(.unchanged)
        XCTAssertEqual(p.interval, 60)
        p.note(.changed)
        XCTAssertEqual(p.interval, 30)
        p.note(.failed); XCTAssertEqual(p.interval, 60)
        p.note(.failed); XCTAssertEqual(p.interval, 120)
        p.note(.failed); XCTAssertEqual(p.interval, 240)
        p.note(.failed); XCTAssertEqual(p.interval, 300)
        p.note(.failed); XCTAssertEqual(p.interval, 300, "error backoff caps at 5 min")
        p.noteActivity()
        XCTAssertEqual(p.interval, 30)
    }

    func testPassThrottle() {
        XCTAssertTrue(RemotePollPolicy.shouldRun(elapsedSinceLastPass: nil, force: false))
        XCTAssertFalse(RemotePollPolicy.shouldRun(elapsedSinceLastPass: 5, force: false))
        XCTAssertTrue(RemotePollPolicy.shouldRun(elapsedSinceLastPass: 5, force: true))
        XCTAssertTrue(RemotePollPolicy.shouldRun(elapsedSinceLastPass: 15, force: false))
        XCTAssertLessThanOrEqual(RemotePollPolicy.appKeepAlive, RemotePollPolicy.idleInterval)
    }
}
