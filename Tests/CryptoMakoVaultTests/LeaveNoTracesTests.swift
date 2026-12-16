import CryptoMakoShared
import XCTest

/// 1.2.10 "Leave no traces when locked".
final class LeaveNoTracesTests: XCTestCase {
    private var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("lnt-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
    }

    func testOnlyManualLockAsksToConfirm() {
        XCTAssertTrue(LeaveNoTraces.Trigger.manual.asksToConfirm)
        XCTAssertFalse(LeaveNoTraces.Trigger.quit.asksToConfirm)
        XCTAssertFalse(LeaveNoTraces.Trigger.sleep.asksToConfirm)
        XCTAssertFalse(LeaveNoTraces.Trigger.cleanup.asksToConfirm)
    }

    func testSleepAndCleanupNeverPromptAboutPendingUploads() {
        XCTAssertTrue(LeaveNoTraces.Trigger.manual.canAskAboutPending)
        XCTAssertTrue(LeaveNoTraces.Trigger.quit.canAskAboutPending)
        XCTAssertFalse(LeaveNoTraces.Trigger.sleep.canAskAboutPending)
        XCTAssertFalse(LeaveNoTraces.Trigger.cleanup.canAskAboutPending)
        XCTAssertLessThan(LeaveNoTraces.Trigger.sleep.uploadWait, LeaveNoTraces.Trigger.manual.uploadWait)
    }

    func testHelpTextStatesTheLimits() {
        let help = LeaveNoTraces.settingHelp.lowercased()
        for needle in ["bucket", "time machine", "snapshot", "swap", "ssd", "shared or exported", "filevault"] {
            XCTAssertTrue(help.contains(needle), "help must mention \(needle)")
        }
        XCTAssertEqual(LeaveNoTraces.settingTitle, "Leave no traces when locked")
        XCTAssertFalse(LeaveNoTraces.erasedItems.isEmpty)
    }

    func testTempFileSelection() {
        let now = Date()
        let old = now.addingTimeInterval(-3600)
        let fresh = now.addingTimeInterval(-5)
        let entries: [(name: String, modified: Date)] = [
            ("cryptomako-enc-1.c9r", fresh),
            ("cryptomako-ABC.c9r", old),
            ("fuse-\(UUID().uuidString)", fresh),
            ("fuse-notauuid", old),
            ("other-app.tmp", old),
        ]
        let idle = Set(NoTracesTempFiles.namesToDelete(entries: entries, now: now, othersBusy: false))
        XCTAssertEqual(idle.count, 3)
        XCTAssertFalse(idle.contains("other-app.tmp"))
        XCTAssertFalse(idle.contains("fuse-notauuid"))
        let busy = NoTracesTempFiles.namesToDelete(entries: entries, now: now, othersBusy: true)
        XCTAssertEqual(busy, ["cryptomako-ABC.c9r"], "while others transfer, only stale files go")
    }

    func testTempSweepDeletesOnlyOurFiles() throws {
        let ours = dir.appendingPathComponent("cryptomako-\(UUID().uuidString)")
        let theirs = dir.appendingPathComponent("keep-me.txt")
        try Data("x".utf8).write(to: ours)
        try Data("y".utf8).write(to: theirs)
        XCTAssertEqual(NoTracesTempFiles.sweep(in: dir, othersBusy: false), 1)
        XCTAssertFalse(FileManager.default.fileExists(atPath: ours.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: theirs.path))
    }

    func testFinderCachesLiveInATimeMachineExcludedFolder() throws {
        let files = VaultStateFiles(suffix: "v1", directory: dir)
        let ledger = try XCTUnwrap(files.remoteChanges)
        XCTAssertEqual(ledger.deletingLastPathComponent().lastPathComponent, VaultStateFiles.cacheDirectoryName)
        let cacheDir = try XCTUnwrap(files.cacheDirectory)
        XCTAssertTrue(BackupExclusion.isExcluded(cacheDir))
        XCTAssertEqual(files.lockState?.deletingLastPathComponent().standardizedFileURL, dir.standardizedFileURL, "lock state stays put")
        for url in files.finderCacheFiles {
            XCTAssertEqual(url.deletingLastPathComponent().lastPathComponent, VaultStateFiles.cacheDirectoryName)
        }
    }

    func testPre1210CacheFilesAreMovedOnFirstUse() throws {
        let files = VaultStateFiles(suffix: "v1", directory: dir)
        let old = try XCTUnwrap(files.url(base: "capability-refresh-v2"))
        try Data("{}".utf8).write(to: old)
        let new = try XCTUnwrap(files.capabilityRefresh)
        XCTAssertFalse(FileManager.default.fileExists(atPath: old.path))
        XCTAssertEqual(try Data(contentsOf: new), Data("{}".utf8))
        XCTAssertTrue(files.legacyFinderCacheFiles.contains(old), "legacy paths are wiped too")
    }

    func testLedgerNeverHoldsCleartextNames() {
        let v1 = RemoteChangeDiff.fileVersion(name: "Tax return 2026.pdf", eTag: "e", size: 3)
        let v2 = RemoteChangeDiff.directoryVersion(name: "Medical")
        XCTAssertFalse(v1.contains("Tax"))
        XCTAssertFalse(v2.contains("Medical"))
        XCTAssertNotEqual(RemoteChangeDiff.directoryVersion(name: "A"), RemoteChangeDiff.directoryVersion(name: "B"))
        XCTAssertEqual(RemoteChangeDiff.nameHash("x"), RemoteChangeDiff.nameHash("x"))
    }

    func testFinderNameIsNeverBareCryptoMako() {
        XCTAssertNil(VaultFinderName.storedFinderName("CryptoMako"))
        XCTAssertNil(VaultFinderName.storedFinderName("  cryptomako "))
        XCTAssertEqual(VaultFinderName.effectiveFinderName(custom: "CryptoMako", vaultName: "TrueNAS"), "CryptoMako - TrueNAS")
        XCTAssertEqual(VaultFinderName.effectiveFinderName(custom: nil, vaultName: "TrueNAS"), "CryptoMako - TrueNAS")
        XCTAssertEqual(VaultFinderName.effectiveFinderName(custom: "Photos", vaultName: "TrueNAS"), "Photos")
        XCTAssertEqual(VaultFinderName.effectiveFinderName(custom: nil, vaultName: "CryptoMako"), "CryptoMako - Vault")
        XCTAssertEqual(VaultFinderName.storedFinderName("CryptoMako - Work"), "CryptoMako - Work")
    }

    func testOldProfilesKeepTheirSetting() throws {
        // "Remove from Mac when locked" (1.2.3–1.2.9) is the same key: it now means no traces.
        let json = #"{"id":"a","name":"V","settings":{},"usesLegacyStorage":false,"addedAt":0,"removeFromMacWhenLocked":true}"#
        if let p = try? JSONDecoder().decode(VaultProfile.self, from: Data(json.utf8)) {
            XCTAssertTrue(p.removeFromMacWhenLocked)
        }
    }
}
