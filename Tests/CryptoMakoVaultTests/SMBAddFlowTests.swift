import XCTest
@testable import CryptoMakoShared

final class SMBAddFlowTests: XCTestCase {
    // MARK: URL validation

    func testParseBasicTarget() throws {
        let t = try SMBAddTarget.parse("  smb://nas.local/Media/photos ")
        XCTAssertEqual(t.normalized, "smb://nas.local/Media/photos")
        XCTAssertEqual(t.host, "nas.local")
        XCTAssertEqual(t.share, "Media")
        XCTAssertNil(t.port)
        XCTAssertEqual(t.probePort, 445)
    }

    func testParseExplicitPortIsProbed() throws {
        let t = try SMBAddTarget.parse("smb://10.1.1.3:1445/backup")
        XCTAssertEqual(t.host, "10.1.1.3")
        XCTAssertEqual(t.probePort, 1445)
    }

    func testParseUNC() throws {
        let t = try SMBAddTarget.parse(#"\\server\share\sub"#)
        XCTAssertEqual(t.normalized, "smb://server/share/sub")
        XCTAssertEqual(t.share, "share")
    }

    func testParseRejectsBadInput() {
        XCTAssertThrowsError(try SMBAddTarget.parse("")) { XCTAssertEqual($0 as? SMBSourceURL.ParseError, .empty) }
        XCTAssertThrowsError(try SMBAddTarget.parse("smb://")) { _ in }
        XCTAssertThrowsError(try SMBAddTarget.parse("smb://server")) { XCTAssertEqual($0 as? SMBSourceURL.ParseError, .missingShare) }
        XCTAssertThrowsError(try SMBAddTarget.parse("afp://server/share")) { XCTAssertEqual($0 as? SMBSourceURL.ParseError, .notSMB) }
        XCTAssertThrowsError(try SMBAddTarget.parse("https://server/share")) { XCTAssertEqual($0 as? SMBSourceURL.ParseError, .notSMB) }
    }

    // MARK: Preflight classification

    func testPreflightClassification() {
        XCTAssertEqual(SMBPreflight.classify(posixErrno: ECONNREFUSED), .refused)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: EHOSTUNREACH), .noRoute)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: ENETUNREACH), .noRoute)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: EHOSTDOWN), .noRoute)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: ETIMEDOUT), .timedOut)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: nil, timedOut: true), .timedOut)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: nil, dnsFailed: true), .nameNotResolved)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: EHOSTUNREACH, localNetworkDenied: true), .inconclusive)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: EPERM), .inconclusive)
        XCTAssertEqual(SMBPreflight.classify(posixErrno: EIO), .failed(EIO))
    }

    func testPreflightAllowsMountOnlyWhenReachableOrInconclusive() {
        XCTAssertTrue(SMBPreflight.allowsMount(.reachable))
        XCTAssertTrue(SMBPreflight.allowsMount(.inconclusive))
        for o: SMBPreflightOutcome in [.refused, .noRoute, .nameNotResolved, .timedOut, .failed(5)] {
            XCTAssertFalse(SMBPreflight.allowsMount(o))
            let msg = SMBPreflight.failureMessage(o, host: "badhost", port: 445)
            XCTAssertNotNil(msg)
            XCTAssertTrue(msg!.hasPrefix("Can't reach badhost on port 445"), msg!)
        }
        XCTAssertNil(SMBPreflight.failureMessage(.reachable, host: "h", port: 445))
        XCTAssertNil(SMBPreflight.failureMessage(.inconclusive, host: "h", port: 445))
    }

    func testNetFSStatusClassification() {
        XCTAssertEqual(SMBNetFSStatus.classify(ENOENT, passwordProvided: true), .shareNotFound)
        XCTAssertEqual(SMBNetFSStatus.classify(-6003, passwordProvided: true), .shareNotFound)
        XCTAssertEqual(SMBNetFSStatus.classify(EAUTH, passwordProvided: true), .authFailed)
        XCTAssertEqual(SMBNetFSStatus.classify(EAUTH, passwordProvided: false), .needsSystemConnectUI)
        XCTAssertEqual(SMBNetFSStatus.classify(EPERM, passwordProvided: true), .needsSystemConnectUI)
        XCTAssertEqual(SMBNetFSStatus.classify(EHOSTUNREACH, passwordProvided: true), .unreachable)
        XCTAssertEqual(SMBNetFSStatus.classify(ETIMEDOUT, passwordProvided: false), .unreachable)
        XCTAssertEqual(SMBNetFSStatus.classify(ENOTSUP, passwordProvided: true), .notSupported)
        XCTAssertEqual(SMBNetFSStatus.classify(-128, passwordProvided: true), .cancelled)
        XCTAssertEqual(SMBNetFSStatus.classify(12345, passwordProvided: true), .other)
    }

    // MARK: Poll loop

    func testPollerReturnsWhenMountAppears() async throws {
        let counter = SMBPollCounter()
        let found: String = try await SMBMountPoller.waitForMount(
            timeout: .seconds(10),
            interval: .milliseconds(1),
            check: { await counter.next() >= 3 ? "/Volumes/share" : nil },
            sleep: { _ in }
        )
        XCTAssertEqual(found, "/Volumes/share")
    }

    func testPollerTimesOutWithInjectedSleep() async {
        let counter = SMBPollCounter()
        do {
            let _: String = try await SMBMountPoller.waitForMount(
                timeout: .seconds(40),
                interval: .milliseconds(500),
                check: { _ = await counter.next(); return nil },
                sleep: { _ in }
            )
            XCTFail("expected timeout")
        } catch {
            XCTAssertTrue(error is SMBMountPoller.TimedOut)
        }
        let n = await counter.value
        XCTAssertEqual(n, 81) // 80 rounds + final check, no real waiting
    }

    func testPollerStopsPromptlyOnCancel() async {
        let start = Date()
        let task = Task<String, Error> {
            try await SMBMountPoller.waitForMount(
                timeout: .seconds(60),
                interval: .milliseconds(500),
                check: { nil }
            )
        }
        try? await Task.sleep(for: .milliseconds(100))
        task.cancel()
        do {
            _ = try await task.value
            XCTFail("expected cancellation")
        } catch {
            XCTAssertTrue(error is CancellationError, "\(error)")
        }
        XCTAssertLessThan(Date().timeIntervalSince(start), 3)
    }

    func testCancellableRunReturnsBeforeBlockingWorkFinishes() async {
        let start = Date()
        let task = Task<Int, Error> {
            try await SMBCancellable.run {
                Thread.sleep(forTimeInterval: 5) // stands in for an uninterruptible NetFS call
                return 1
            }
        }
        try? await Task.sleep(for: .milliseconds(100))
        task.cancel()
        do {
            _ = try await task.value
            XCTFail("expected cancellation")
        } catch {
            XCTAssertTrue(error is CancellationError, "\(error)")
        }
        XCTAssertLessThan(Date().timeIntervalSince(start), 2)
    }

    func testCancellableRunPassesThroughResultAndError() async throws {
        let v = try await SMBCancellable.run { 42 }
        XCTAssertEqual(v, 42)
        struct Boom: Error {}
        do {
            _ = try await SMBCancellable.run { () throws -> Int in throw Boom() }
            XCTFail("expected error")
        } catch {
            XCTAssertTrue(error is Boom)
        }
    }

    // MARK: Nothing is persisted on failure

    @MainActor
    func testFailedMountIsNotCommitted() async throws {
        let target = try SMBAddTarget.parse("smb://nas/wrongshare")
        var committed: [String] = []
        struct MountFailed: Error {}
        do {
            _ = try await SMBAddFlow.run(
                target: target,
                preflight: { _ in .reachable },
                mount: { _ -> String in throw MountFailed() },
                commit: { committed.append($0); return true }
            )
            XCTFail("expected failure")
        } catch {
            XCTAssertTrue(error is MountFailed)
        }
        XCTAssertTrue(committed.isEmpty)
    }

    @MainActor
    func testUnreachableHostSkipsMountAndCommit() async throws {
        let target = try SMBAddTarget.parse("smb://10.9.9.9/share")
        let mounts = SMBPollCounter()
        var committed = 0
        do {
            _ = try await SMBAddFlow.run(
                target: target,
                preflight: { _ in .refused },
                mount: { _ -> String in _ = await mounts.next(); return "/Volumes/share" },
                commit: { _ in committed += 1; return true }
            )
            XCTFail("expected preflight failure")
        } catch let SMBAddFlowError.preflightFailed(message) {
            XCTAssertTrue(message.hasPrefix("Can't reach 10.9.9.9 on port 445"), message)
        }
        let m = await mounts.value
        XCTAssertEqual(m, 0)
        XCTAssertEqual(committed, 0)
    }

    @MainActor
    func testCancelledAddIsNotCommitted() async throws {
        let target = try SMBAddTarget.parse("smb://nas/share")
        var committed = 0
        let task = Task { @MainActor () -> Bool in
            try await SMBAddFlow.run(
                target: target,
                preflight: { _ in .reachable },
                mount: { _ -> String in
                    try await SMBMountPoller.waitForMount(timeout: .seconds(60), interval: .milliseconds(200), check: { nil })
                },
                commit: { _ in committed += 1; return true }
            )
        }
        try? await Task.sleep(for: .milliseconds(100))
        task.cancel()
        do {
            _ = try await task.value
            XCTFail("expected cancellation")
        } catch {
            XCTAssertTrue(error is CancellationError, "\(error)")
        }
        XCTAssertEqual(committed, 0)
    }

    @MainActor
    func testSuccessfulMountCommitsOnce() async throws {
        let target = try SMBAddTarget.parse("smb://nas/share")
        var committed: [String] = []
        var phases: [SMBAddPhase] = []
        let ok = try await SMBAddFlow.run(
            target: target,
            onPhase: { phases.append($0) },
            preflight: { _ in .reachable },
            mount: { _ in "/Volumes/share" },
            commit: { committed.append($0); return true }
        )
        XCTAssertTrue(ok)
        XCTAssertEqual(committed, ["/Volumes/share"])
        XCTAssertEqual(phases, [.checkingServer, .mounting])
    }
}

private actor SMBPollCounter {
    private(set) var value = 0
    func next() -> Int {
        value += 1
        return value
    }
}
