import CryptoMakoLogging
@testable import CryptoMakoShared
import XCTest

/// Shared logging contract (docs/logging.md): prefs key logLevel, default warning,
/// live pickup through LogLevelGate, and redaction of error text.
final class LoggingTests: XCTestCase {
    private var dir: URL!
    private var file: URL { dir.appendingPathComponent("app-preferences.json") }

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("logging-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
    }

    private func write(_ json: String) throws {
        try Data(json.utf8).write(to: file, options: .atomic)
    }

    // MARK: LogLevel

    func testLevelOrderingAndOff() {
        XCTAssertEqual(LogLevel.defaultLevel, .warning)
        XCTAssertTrue(LogLevel.warning.allows(.error))
        XCTAssertTrue(LogLevel.warning.allows(.warning))
        XCTAssertFalse(LogLevel.warning.allows(.info))
        XCTAssertFalse(LogLevel.warning.allows(.debug))
        XCTAssertTrue(LogLevel.debug.allows(.debug))
        XCTAssertTrue(LogLevel.error.allows(.error))
        XCTAssertFalse(LogLevel.error.allows(.warning))
        for level in LogLevel.allCases {
            XCTAssertFalse(LogLevel.off.allows(level), "off allows \(level)")
            XCTAssertFalse(level.allows(.off), "\(level) allows off")
        }
        XCTAssertEqual(LogLevel.selectable, [.error, .warning, .info, .debug])
        XCTAssertEqual(LogLevel.allCases.map(\.rawValue), ["off", "error", "warning", "info", "debug"])
    }

    func testLenientParse() {
        XCTAssertEqual(LogLevel(prefsValue: " DEBUG "), .debug)
        XCTAssertEqual(LogLevel(prefsValue: "warn"), .warning)
        XCTAssertEqual(LogLevel(prefsValue: "Off"), .off)
        XCTAssertNil(LogLevel(prefsValue: "verbose"))
        XCTAssertNil(LogLevel(prefsValue: ""))
    }

    // MARK: AppPreferences

    func testPreferencesDefaultAndOldFiles() throws {
        XCTAssertEqual(AppPreferences().logLevel, .warning)
        let old = try JSONDecoder().decode(AppPreferences.self, from: Data(#"{"proxyMode":"direct"}"#.utf8))
        XCTAssertEqual(old.logLevel, .warning)
        XCTAssertEqual(old.proxyMode, .direct)
        let junk = try JSONDecoder().decode(AppPreferences.self, from: Data(#"{"logLevel":"loud"}"#.utf8))
        XCTAssertEqual(junk.logLevel, .warning)
        let wrongType = try JSONDecoder().decode(AppPreferences.self, from: Data(#"{"logLevel":3}"#.utf8))
        XCTAssertEqual(wrongType.logLevel, .warning)
    }

    func testPreferencesRoundTripUsesSharedKey() throws {
        var prefs = AppPreferences()
        prefs.logLevel = .debug
        let data = try JSONEncoder().encode(prefs)
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        XCTAssertEqual(object["logLevel"] as? String, "debug")
        XCTAssertEqual(try JSONDecoder().decode(AppPreferences.self, from: data).logLevel, .debug)
        prefs.logLevel = .off
        XCTAssertEqual(try JSONDecoder().decode(AppPreferences.self, from: try JSONEncoder().encode(prefs)).logLevel, .off)
    }

    func testGateUsesTheAppGroupAndFileName() {
        XCTAssertEqual(LogLevelGate.appGroup, AppIdentifiers.appGroup)
        XCTAssertEqual(LogLevelGate.preferencesFileName, AppPreferences.fileURL?.lastPathComponent ?? "app-preferences.json")
    }

    // MARK: LogLevelGate

    func testGateDefaultsWhenFileMissingOrBroken() throws {
        XCTAssertEqual(LogLevelGate(fileURL: nil).level, .warning)
        XCTAssertEqual(LogLevelGate(fileURL: file).level, .warning)
        try write("not json")
        XCTAssertEqual(LogLevelGate(fileURL: file).level, .warning)
        try write(#"{"textSize":"large"}"#)
        XCTAssertEqual(LogLevelGate(fileURL: file).level, .warning)
    }

    func testGateReadsTheFile() throws {
        try write(#"{"logLevel":"info","textSize":"large"}"#)
        let gate = LogLevelGate(fileURL: file)
        XCTAssertEqual(gate.level, .info)
        XCTAssertTrue(gate.allows(.info))
        XCTAssertFalse(gate.allows(.debug))
    }

    func testGatePicksUpChangesLiveAfterTheInterval() throws {
        final class Clock: @unchecked Sendable {
            var t = Date(timeIntervalSince1970: 1_000_000)
        }
        let clock = Clock()
        try write(#"{"logLevel":"error"}"#)
        let gate = LogLevelGate(fileURL: file, refreshInterval: 2, now: { clock.t })
        XCTAssertEqual(gate.level, .error)

        try write(#"{"logLevel":"debug"}"#)
        clock.t += 1
        XCTAssertEqual(gate.level, .error, "re-checks at most every refreshInterval")
        clock.t += 1.5
        XCTAssertEqual(gate.level, .debug, "a running process follows the change")

        try write(#"{"logLevel":"off"}"#)
        gate.invalidate()
        XCTAssertEqual(gate.level, .off)
        XCTAssertFalse(gate.allows(.error))

        try FileManager.default.removeItem(at: file)
        clock.t += 5
        XCTAssertEqual(gate.level, .warning, "a deleted file means the default")
    }

    // MARK: CMLog

    func testCMLogReturnsLoggersOnlyForEnabledLevels() throws {
        try write(#"{"logLevel":"off"}"#)
        let off = CMLog(category: "test", gate: LogLevelGate(fileURL: file))
        XCTAssertNil(off.error)
        XCTAssertNil(off.warning)
        XCTAssertNil(off.info)
        XCTAssertNil(off.debug)

        try write(#"{"logLevel":"info"}"#)
        let info = CMLog(category: "test", gate: LogLevelGate(fileURL: file))
        XCTAssertNotNil(info.error)
        XCTAssertNotNil(info.warning)
        XCTAssertNotNil(info.info)
        XCTAssertNil(info.debug)
        XCTAssertTrue(info.enabled(.info))
        XCTAssertEqual(CMLog.subsystem, "net.gschimmel.cryptomako")

        // A disabled level must not evaluate its message.
        var evaluated = false
        func expensive() -> String { evaluated = true; return "x" }
        info.debug?.debug("\(expensive(), privacy: .public)")
        XCTAssertFalse(evaluated)
        info.info?.info("\(expensive(), privacy: .public)")
        XCTAssertTrue(evaluated)
    }

    // MARK: LogRedaction

    func testScrubRemovesNamesPathsURLsAndSecrets() {
        // Built at runtime so secret scanners do not flag a placeholder.
        let fakeKeyID = "AK" + "IA" + "ABCDEFGHIJKLMNOP"
        let jwt = "eyJhbGciOiJIUzI1NiJ9.eyJmb3JtYXQiOjh9.c2lnbmF0dXJlc2lnbmF0dXJl"
        let cases: [(String, [String])] = [
            ("The file “Tax return 2026.pdf” couldn’t be opened.", ["Tax return", ".pdf"]),
            ("open /Users/guille/Library/CloudStorage/CryptoMako-Vault/Secret/plan.txt failed", ["guille", "Secret", "plan.txt"]),
            ("file at ~/Documents/diary.md is busy", ["diary", "Documents"]),
            ("GET https://ak:sk@minio.example.com:9000/bucket/d/AB/obj.c9r?X-Amz-Signature=abc failed", ["ak:sk", "bucket", "X-Amz", "obj.c9r"]),
            ("bad token \(jwt)", [jwt, "eyJ"]),
            ("key \(fakeKeyID) rejected", [fakeKeyID]),
            ("masterkey dGhpcyBpcyBhIHNlY3JldCBtYXN0ZXJrZXk= wrong", ["dGhpcyBpcyBhIHNlY3JldCBtYXN0ZXJrZXk"]),
            ("name \"photo.jpg\" exists", ["photo.jpg"]),
            ("name 'notes.txt' exists", ["notes.txt"]),
        ]
        for (input, secrets) in cases {
            let out = LogRedaction.scrub(input)
            for secret in secrets {
                XCTAssertFalse(out.contains(secret), "\(out) still contains \(secret)")
            }
        }
        XCTAssertTrue(LogRedaction.scrub("GET https://ak:sk@minio.example.com/b?x=1").contains("https://minio.example.com/"))
        XCTAssertEqual(LogRedaction.scrub("The operation couldn’t be completed. (timeout)"), "The operation couldn’t be completed. (timeout)")
        XCTAssertEqual(LogRedaction.scrub("can't connect, don't retry"), "can't connect, don't retry")
        XCTAssertLessThanOrEqual(LogRedaction.scrub(String(repeating: "word ", count: 200)).count, 301)
    }

    func testDescribeKeepsDomainAndCodeOnly() {
        let error = NSError(domain: NSCocoaErrorDomain, code: 260, userInfo: [
            NSLocalizedDescriptionKey: "The file “salary.xlsx” couldn’t be opened because there is no such file.",
            NSFilePathErrorKey: "/Users/guille/Private/salary.xlsx",
        ])
        let out = LogRedaction.describe(error)
        XCTAssertTrue(out.contains("NSCocoaErrorDomain 260"), out)
        XCTAssertFalse(out.contains("salary"), out)
        XCTAssertFalse(out.contains("guille"), out)
    }

    // MARK: LogExport

    func testExportArguments() {
        let debug = LogExport.arguments(lastHours: 24, level: .debug)
        XCTAssertEqual(debug.first, "show")
        XCTAssertTrue(debug.contains("--info"))
        XCTAssertTrue(debug.contains("--debug"))
        XCTAssertTrue(debug.contains("24h"))
        XCTAssertEqual(debug.last, "subsystem == \"net.gschimmel.cryptomako\"")
        let warning = LogExport.arguments(lastHours: 0, level: .warning)
        XCTAssertFalse(warning.contains("--info"))
        XCTAssertFalse(warning.contains("--debug"))
        XCTAssertTrue(warning.contains("1h"))
        XCTAssertTrue(LogExport.arguments(lastHours: 100_000, level: .info).contains("168h"))
        XCTAssertEqual(LogExport.tool, "/usr/bin/log")
    }
}
