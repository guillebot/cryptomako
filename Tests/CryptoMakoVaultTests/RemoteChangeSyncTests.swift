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

    func testTouchOfUnknownFolderWithoutAKnownContainerIsIgnored() {
        var ledger = RemoteChangeLedger(epoch: "E")
        XCTAssertFalse(ledger.touch(dirId: "nope", at: t0))
        XCTAssertTrue(ledger.dirs.isEmpty, "no parent identifier known: never guess one")
    }

    func testLedgerIsBounded() {
        var ledger = RemoteChangeLedger(epoch: "E")
        for i in 0..<(RemoteChangeLedger.maxDirectories + 20) {
            // Nested folders (`d:/x` would be a pinned top-level folder).
            ledger.record(dirId: "d\(i)", containerId: "d:P/d\(i)", children: [:], at: t0.addingTimeInterval(Double(i)))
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

    // MARK: Top-level pinning and re-seeding (Backups/backupsfotosarte not showing)

    private func deep(_ ledger: inout RemoteChangeLedger, count: Int, from start: TimeInterval = 100) {
        for i in 0..<count {
            ledger.record(dirId: "deep\(i)", containerId: "d:P/deep\(i)", children: [:], at: t0.addingTimeInterval(start + Double(i)))
        }
    }

    func testTopLevelFolderSurvivesEvictionByDeepSubfolders() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "", containerId: "root", children: [
            "d:/BACKUPS": RemoteChangeDiff.directoryVersion(name: "Backups"),
            "f:/readme": RemoteChangeDiff.fileVersion(name: "readme", eTag: "e", size: 1),
        ], at: t0)
        ledger.record(dirId: "BACKUPS", containerId: "d:/BACKUPS", children: [:], at: t0)
        deep(&ledger, count: RemoteChangeLedger.maxDirectories + 50)
        XCTAssertNotNil(ledger.dirs[""], "root stays pinned")
        XCTAssertNotNil(ledger.dirs["BACKUPS"], "direct children of the root stay pinned")
        XCTAssertNil(ledger.dirs["deep0"], "deep folders are still evicted LRU")
        XCTAssertLessThanOrEqual(ledger.dirs.count, RemoteChangeLedger.maxDirectories)
    }

    func testTopLevelFolderEnumeratedBeforeRootIsPinnedByItsContainer() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "BACKUPS", containerId: "d:/BACKUPS", children: [:], at: t0)
        deep(&ledger, count: RemoteChangeLedger.maxDirectories + 5)
        XCTAssertNotNil(ledger.dirs["BACKUPS"])
    }

    func testTopLevelFoldersAreNotStarvedOutOfPolling() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "", containerId: "root", children: [
            "d:/BACKUPS": RemoteChangeDiff.directoryVersion(name: "Backups"),
            "d:/DOCS": RemoteChangeDiff.directoryVersion(name: "Documents"),
        ], at: t0)
        ledger.record(dirId: "BACKUPS", containerId: "d:/BACKUPS", children: [:], at: t0)
        ledger.record(dirId: "DOCS", containerId: "d:/DOCS", children: [:], at: t0)
        // Plenty of deep folders, all active after Backups.
        deep(&ledger, count: 200)
        for i in 0..<200 { ledger.touch(dirId: "deep\(i)", at: t0.addingTimeInterval(1000 + Double(i))) }
        let polled = ledger.directoriesToPoll().map(\.dirId)
        XCTAssertEqual(polled.count, RemoteChangeLedger.maxPolledDirectories)
        XCTAssertEqual(polled.first, "")
        XCTAssertTrue(polled.contains("BACKUPS"), "Backups must get a polling slot")
        XCTAssertTrue(polled.contains("DOCS"))
        XCTAssertEqual(Set(polled.prefix(3)), ["", "BACKUPS", "DOCS"])
    }

    func testManyTopLevelFoldersTakeTurns() {
        var ledger = RemoteChangeLedger(epoch: "E")
        var rootChildren: [String: String] = [:]
        for i in 0..<3 { rootChildren["d:/T\(i)"] = RemoteChangeDiff.directoryVersion(name: "T\(i)") }
        ledger.record(dirId: "", containerId: "root", children: rootChildren, at: t0)
        for i in 0..<3 {
            ledger.record(dirId: "T\(i)", containerId: "d:/T\(i)", children: [:], at: t0.addingTimeInterval(Double(i)))
        }
        // Limit 2: root + the least recently listed top-level folder.
        XCTAssertEqual(ledger.directoriesToPoll(limit: 2).map(\.dirId), ["", "T0"])
        ledger.record(dirId: "T0", containerId: "d:/T0", children: [:], at: t0.addingTimeInterval(50))
        XCTAssertEqual(ledger.directoriesToPoll(limit: 2).map(\.dirId), ["", "T1"])
    }

    func testEvictedTopLevelFolderIsRestoredAndItsNewRemoteChildIsAnAdd() {
        // State left by <= 1.2.13: root lists Backups, but Backups itself was evicted.
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "", containerId: "root", children: [
            "d:/BACKUPS": RemoteChangeDiff.directoryVersion(name: "Backups"),
        ], at: t0)
        ledger.dirs["BACKUPS"] = nil
        XCTAssertFalse(ledger.directoriesToPoll().map(\.dirId).contains("BACKUPS"))
        XCTAssertTrue(ledger.restoreTopLevelDirectories(at: t0.addingTimeInterval(5)))
        let backups = ledger.dirs["BACKUPS"]
        XCTAssertEqual(backups?.containerId, "d:/BACKUPS")
        XCTAssertEqual(backups?.children, [:])
        XCTAssertTrue(ledger.directoriesToPoll().map(\.dirId).contains("BACKUPS"))
        // Remote Backups/ now has backupsfotosfamilia and the new backupsfotosarte.
        let current = [
            "d:BACKUPS/FAM": RemoteChangeDiff.directoryVersion(name: "backupsfotosfamilia"),
            "d:BACKUPS/ARTE": RemoteChangeDiff.directoryVersion(name: "backupsfotosarte"),
        ]
        let d = RemoteChangeDiff.diff(known: backups?.children ?? [:], current: current)
        XCTAssertEqual(d.upserted, ["d:BACKUPS/ARTE", "d:BACKUPS/FAM"])
        XCTAssertTrue(d.deleted.isEmpty, "a folder not listed yet never reports deletes")
        XCTAssertFalse(ledger.restoreTopLevelDirectories(at: t0.addingTimeInterval(6)), "idempotent")
    }

    func testTouchReAddsAnEvictedFolderFinderLooksAt() {
        var ledger = RemoteChangeLedger(epoch: "E")
        // Finder looks up the folder itself: its identifier is the container.
        XCTAssertTrue(ledger.touch(dirId: "DEEP", containerId: "d:P/DEEP", at: t0))
        XCTAssertEqual(ledger.dirs["DEEP"]?.containerId, "d:P/DEEP")
        XCTAssertEqual(ledger.dirs["DEEP"]?.children, [:])
        XCTAssertFalse(ledger.touch(dirId: "DEEP", containerId: "d:P/DEEP", at: t0.addingTimeInterval(1)), "known folder: just touched")
        XCTAssertEqual(ledger.dirs["DEEP"]?.activeAt, t0.addingTimeInterval(1))

        // Finder looks up a file inside an evicted folder: recover the parent
        // identifier from the parent's recorded listing.
        ledger.record(dirId: "P", containerId: "d:/P", children: [
            "d:P/Q": RemoteChangeDiff.directoryVersion(name: "Q"),
        ], at: t0)
        XCTAssertTrue(ledger.touch(dirId: "Q", at: t0))
        XCTAssertEqual(ledger.dirs["Q"]?.containerId, "d:P/Q")
        XCTAssertTrue(ledger.directoriesToPoll().map(\.dirId).contains("Q"))
    }

    func testForgottenTopLevelFolderIsNotRestored() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "", containerId: "root", children: [
            "d:/BACKUPS": RemoteChangeDiff.directoryVersion(name: "Backups"),
        ], at: t0)
        ledger.record(dirId: "BACKUPS", containerId: "d:/BACKUPS", children: [:], at: t0)
        XCTAssertEqual(ledger.topLevel?["BACKUPS"], "d:/BACKUPS")
        // Backups deleted remotely: root no longer lists it, the poll forgets it.
        ledger.record(dirId: "", containerId: "root", children: [:], at: t0.addingTimeInterval(1))
        ledger.forget(dirIds: ["BACKUPS"])
        ledger.restoreTopLevelDirectories(at: t0.addingTimeInterval(2))
        XCTAssertNil(ledger.dirs["BACKUPS"])
    }

    func testAliasedTopLevelFolderIsRememberedAcrossEviction() {
        var ledger = RemoteChangeLedger(epoch: "E")
        ledger.record(dirId: "", containerId: "root", children: [
            "a:ALIAS": RemoteChangeDiff.directoryVersion(name: "Backups"),
        ], at: t0)
        ledger.record(dirId: "BACKUPS", containerId: "a:ALIAS", children: [:], at: t0)
        XCTAssertEqual(ledger.topLevel?["BACKUPS"], "a:ALIAS")
        deep(&ledger, count: RemoteChangeLedger.maxDirectories + 5)
        XCTAssertNotNil(ledger.dirs["BACKUPS"], "remembered aliased top-level folder stays pinned")
        ledger.dirs["BACKUPS"] = nil
        ledger.restoreTopLevelDirectories(at: t0)
        XCTAssertEqual(ledger.dirs["BACKUPS"]?.containerId, "a:ALIAS")
    }

    func testDecodesLedgerWrittenByV1213() throws {
        // Exact shape written by 1.2.13: no topLevel key, dates as seconds since 2001.
        let json = """
        {"epoch":"2AF8BD07-C3FD-477A-9E7D-24A7DF7A1969","version":1,"seq":7,"seeded":true,
         "dirs":{
          "":{"dirId":"","containerId":"NSFileProviderRootContainerItemIdentifier",
              "children":{"d:/3E2C05BD-3894-4B4D-960A-41C1A8ED2D14":"d|abc"},
              "listedAt":819301789.511439,"activeAt":819301789.511439},
          "A05B3002-0341-4211-9592-587B58BBE7F8":{"dirId":"A05B3002-0341-4211-9592-587B58BBE7F8",
              "containerId":"d:213F66CA-2EDB-48E9-B518-85CFB452DFBF/A05B3002-0341-4211-9592-587B58BBE7F8",
              "children":{},"listedAt":819290788.625212,"activeAt":819290788.625212}
         }}
        """
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("rcs-old-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let url = dir.appendingPathComponent("fileprovider-remote-changes.json")
        try Data(json.utf8).write(to: url)
        let ledger = try XCTUnwrap(RemoteChangeLedger.load(from: url), "old ledgers must still load")
        XCTAssertEqual(ledger.seq, 7)
        XCTAssertTrue(ledger.seeded)
        XCTAssertNotNil(ledger.dirs["A05B3002-0341-4211-9592-587B58BBE7F8"])
        // The evicted top-level folder from the root listing is back, not listed yet.
        let restored = try XCTUnwrap(ledger.dirs["3E2C05BD-3894-4B4D-960A-41C1A8ED2D14"])
        XCTAssertEqual(restored.containerId, "d:/3E2C05BD-3894-4B4D-960A-41C1A8ED2D14")
        XCTAssertEqual(restored.children, [:])
        XCTAssertTrue(ledger.directoriesToPoll().map(\.dirId).contains("3E2C05BD-3894-4B4D-960A-41C1A8ED2D14"))
        // Round trip keeps the new field.
        ledger.save(to: url)
        XCTAssertEqual(RemoteChangeLedger.load(from: url)?.topLevel?["3E2C05BD-3894-4B4D-960A-41C1A8ED2D14"], "d:/3E2C05BD-3894-4B4D-960A-41C1A8ED2D14")
    }
}
