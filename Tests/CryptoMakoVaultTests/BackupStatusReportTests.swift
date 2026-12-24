import CryptoMakoShared
import Foundation
import XCTest

final class BackupStatusReportTests: XCTestCase {
    private func makeTempDir() throws -> URL {
        let base = FileManager.default.temporaryDirectory
            .appendingPathComponent("cryptomako-backup-status-tests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        addTeardownBlock {
            try? FileManager.default.removeItem(at: base)
        }
        return base
    }

    private func posixPermissions(of url: URL) throws -> Int {
        let attrs = try FileManager.default.attributesOfItem(atPath: url.path)
        let num = try XCTUnwrap(attrs[.posixPermissions] as? NSNumber)
        return num.intValue & 0o777
    }

    func testSnapshotRoundTripAndSchemaVersion() throws {
        let now = Date(timeIntervalSince1970: 1_798_137_000)
        let started = now.addingTimeInterval(-120)
        let lastRun = BackupStatusLastRun(
            runId: "run-1",
            engine: .native,
            startedAt: started,
            finishedAt: now,
            status: .succeeded,
            filesUploaded: 15,
            filesDeleted: 2,
            bytesUploaded: 4096
        )
        let snapshot = BackupStatusSnapshot(
            updatedAt: now,
            host: "mac-studio.local",
            platform: .macos,
            appVersion: "1.2.15 (140)",
            vaults: [
                BackupStatusVault(
                    id: "v1",
                    name: "TrueNAS",
                    storageMode: .s3,
                    endpoint: "https://user:pass@s3.example.internal/custom?token=abc",
                    bucket: "vaults",
                    prefix: "main/",
                    unlocked: true,
                    mounted: true,
                    mountPath: "/Users/guille/Library/CloudStorage/CryptoMako-TrueNAS",
                    status: "mounted"
                ),
                BackupStatusVault(
                    id: "v2",
                    name: "Local Vault",
                    storageMode: .local,
                    localPath: "/Volumes/SSD/Vault",
                    unlocked: false,
                    mounted: false,
                    status: "locked"
                ),
            ],
            sources: [
                BackupStatusSource(
                    id: "s1",
                    label: "Photos",
                    kind: .smb,
                    sourcePath: "/Volumes/Media/Photos",
                    smbServer: "truenas.local",
                    smbShare: "Media",
                    destinationVaultId: "v1",
                    destinationVaultName: "TrueNAS",
                    destinationFolder: "Backups/Photos",
                    mode: .sync,
                    lastFullSyncAt: now,
                    lastRun: lastRun
                )
            ],
            activeRun: BackupStatusActiveRun(
                runId: "run-2",
                startedAt: now,
                engine: .native,
                vaultId: "v1",
                vaultName: "TrueNAS",
                sourceIds: ["s1"],
                mode: .sync,
                phase: "uploading",
                filesUploaded: 3,
                filesDeleted: 0,
                bytesUploaded: 1024,
                totalFiles: 10,
                totalBytes: 8192
            )
        )

        let data = try BackupStatusWriter.makeStatusEncoder().encode(snapshot)
        let raw = try XCTUnwrap(String(data: data, encoding: .utf8))
        XCTAssertTrue(raw.contains("\"schemaVersion\" : 1"))
        XCTAssertTrue(raw.contains("Z\""))
        XCTAssertFalse(raw.contains("user:pass"))
        XCTAssertFalse(raw.contains("token=abc"))
        XCTAssertTrue(raw.contains("https://s3.example.internal/custom"))

        let decoded = try BackupStatusWriter.makeDecoder().decode(BackupStatusSnapshot.self, from: data)
        XCTAssertEqual(decoded, snapshot)
        XCTAssertEqual(decoded.schemaVersion, 1)
    }

    func testRunRecordRoundTripAndErrorRedaction() throws {
        let start = Date(timeIntervalSince1970: 1_798_137_000)
        let end = start.addingTimeInterval(45)
        let secretError = #"PUT failed for "SecretTaxReturn2026.pdf" at /Users/guille/Documents/secret.pdf with AKIAIOSFODNN7EXAMPLE and https://admin:hunter2@s3.example.com/bucket?X-Amz-Signature=deadbeef1234567890abcdef12345678"#
        let record = BackupRunRecord(
            runId: "run-err",
            host: "mac-studio.local",
            platform: .macos,
            appVersion: "1.2.15 (140)",
            engine: .native,
            startedAt: start,
            finishedAt: end,
            status: .failed,
            vaultId: "v1",
            vaultName: "TrueNAS",
            destinationEndpoint: "https://s3.example.com",
            destinationBucket: "vaults",
            destinationPrefix: "main/",
            sources: [
                BackupRunSourceSummary(
                    id: "s1",
                    label: "Documents",
                    kind: .local,
                    sourcePath: "/Users/guille/Documents",
                    destinationFolder: "Backups/Documents",
                    mode: .backup
                )
            ],
            filesUploaded: 2,
            filesDeleted: 0,
            bytesUploaded: 512,
            error: secretError
        )

        let scrubbed = try XCTUnwrap(record.error)
        XCTAssertFalse(scrubbed.contains("SecretTaxReturn2026.pdf"))
        XCTAssertFalse(scrubbed.contains("/Users/guille/Documents/secret.pdf"))
        XCTAssertFalse(scrubbed.contains("AKIAIOSFODNN7EXAMPLE"))
        XCTAssertFalse(scrubbed.contains("hunter2"))
        XCTAssertFalse(scrubbed.contains("deadbeef1234567890abcdef12345678"))

        let data = try BackupStatusWriter.makeRunLineEncoder().encode(record)
        let line = try XCTUnwrap(String(data: data, encoding: .utf8))
        XCTAssertFalse(line.contains("\n"))
        let decoded = try BackupStatusWriter.makeDecoder().decode(BackupRunRecord.self, from: data)
        XCTAssertEqual(decoded, record)
        XCTAssertEqual(decoded.schemaVersion, 1)
        XCTAssertEqual(decoded.durationSeconds, 45)
    }

    func testAtomicWriteAndPermissions() throws {
        let base = try makeTempDir()
        let statusDir = base.appendingPathComponent("CryptoMako", isDirectory: true)
        let writer = BackupStatusWriter(directory: statusDir)

        let snapshot = BackupStatusSnapshot(
            updatedAt: Date(timeIntervalSince1970: 1_798_137_000),
            host: "test-host",
            platform: .macos,
            appVersion: "1.2.15 (140)",
            vaults: [],
            sources: [],
            activeRun: nil
        )
        try writer.writeStatus(snapshot)

        XCTAssertEqual(try posixPermissions(of: statusDir), 0o700)
        XCTAssertEqual(try posixPermissions(of: writer.statusFileURL), 0o600)

        let entries = try FileManager.default.contentsOfDirectory(atPath: statusDir.path)
        XCTAssertEqual(entries, ["status.json"])

        let decoded = try BackupStatusWriter.makeDecoder().decode(
            BackupStatusSnapshot.self,
            from: Data(contentsOf: writer.statusFileURL)
        )
        XCTAssertEqual(decoded, snapshot)
    }

    func testRunsJSONLAppendRotationAndLoadLastRuns() throws {
        let base = try makeTempDir()
        let statusDir = base.appendingPathComponent("CryptoMako", isDirectory: true)
        let writer = BackupStatusWriter(
            directory: statusDir,
            maxRunsBeforeRotate: 6,
            keepRunsOnRotate: 4
        )

        let baseTime = Date(timeIntervalSince1970: 1_798_137_000)
        for i in 1...7 {
            let record = BackupRunRecord(
                runId: "run-\(i)",
                host: "test-host",
                platform: .macos,
                appVersion: "1.2.15 (140)",
                engine: .native,
                startedAt: baseTime.addingTimeInterval(Double(i * 10)),
                finishedAt: baseTime.addingTimeInterval(Double(i * 10 + 5)),
                status: i == 7 ? .cancelled : .succeeded,
                vaultId: "v1",
                vaultName: "Vault",
                sources: [
                    BackupRunSourceSummary(
                        id: "s1",
                        label: "Docs",
                        kind: .local,
                        sourcePath: "/tmp/docs",
                        destinationFolder: "Backups/Docs",
                        mode: .backup
                    )
                ],
                filesUploaded: i,
                filesDeleted: 0,
                bytesUploaded: Int64(i * 100)
            )
            try writer.appendRun(record)
        }

        XCTAssertEqual(try posixPermissions(of: writer.runsFileURL), 0o600)

        let content = try String(contentsOf: writer.runsFileURL, encoding: .utf8)
        let lines = content.split(separator: "\n", omittingEmptySubsequences: true)
        XCTAssertEqual(lines.count, 4)

        let decoder = BackupStatusWriter.makeDecoder()
        let decodedIDs = try lines.map { line -> String in
            let rec = try decoder.decode(BackupRunRecord.self, from: Data(line.utf8))
            return rec.runId
        }
        XCTAssertEqual(decodedIDs, ["run-4", "run-5", "run-6", "run-7"])

        let lastRuns = writer.loadLastRunsBySource()
        XCTAssertEqual(lastRuns["s1"]?.runId, "run-7")
        XCTAssertEqual(lastRuns["s1"]?.status, .cancelled)
    }

    func testParseSMBHostAndShare() {
        let parsed = BackupStatusRedaction.parseSMBHostAndShare(from: "smb://user:secret@nas.local:445/Backups/Mac")
        XCTAssertEqual(parsed.server, "nas.local")
        XCTAssertEqual(parsed.share, "Backups")

        let empty = BackupStatusRedaction.parseSMBHostAndShare(from: nil)
        XCTAssertNil(empty.server)
        XCTAssertNil(empty.share)
    }
}
