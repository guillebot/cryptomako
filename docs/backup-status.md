# Backup status (all platforms)

This is the shared machine-readable contract for exposing CryptoMako's vaults, backup sources, destinations, live backup state, and run history to external monitoring tools (such as data-integrity agents, scripts, or health checks). Each platform writes the same `schemaVersion: 1` JSON format; macOS implements it first and Windows, Linux, iOS, and Android follow this page.

## Files and locations

Every desktop platform writes two files in a user-owned, non-sandboxed state directory (directory mode `0700`, file mode `0600`):

- **`status.json`** — atomically replaced snapshot of current vaults, backup sources, destinations, per-source last run, and any active backup run.
- **`runs.jsonl`** — append-only NDJSON (one compact JSON object per line) recording every completed, failed, or cancelled backup run.

| Platform | Directory | Files |
|---|---|---|
| macOS | `~/Library/Application Support/CryptoMako/` | `status.json`, `runs.jsonl` |
| Windows | `%LOCALAPPDATA%\CryptoMako\` | `status.json`, `runs.jsonl` |
| Linux | `${XDG_STATE_HOME:-~/.local/state}/cryptomako/` | `status.json`, `runs.jsonl` |
| iOS, Android | App-private storage (not directly readable by external processes) | Same JSON payloads for future push/webhook/export |

On macOS, this directory is intentionally outside the App Group container (`~/Library/Group Containers/...`) so external shells and monitoring agents can read it without macOS TCC prompts.

## `status.json` schema (`schemaVersion: 1`)

All timestamps are ISO-8601 UTC strings (e.g. `2026-12-24T18:30:00Z`). Optional fields that do not apply are omitted or `null`.

```json
{
  "schemaVersion": 1,
  "updatedAt": "2026-12-24T18:30:00Z",
  "host": "mac-studio.local",
  "platform": "macos",
  "appVersion": "1.2.15 (140)",
  "vaults": [
    {
      "id": "vault-uuid",
      "name": "TrueNAS Vault",
      "storageMode": "s3",
      "endpoint": "https://s3.example.internal",
      "bucket": "cryptomako",
      "prefix": "primary/",
      "unlocked": true,
      "mounted": true,
      "mountPath": "/Users/guille/Library/CloudStorage/CryptoMako-TrueNAS Vault",
      "status": "mounted"
    }
  ],
  "sources": [
    {
      "id": "source-uuid",
      "label": "Documents",
      "kind": "local",
      "sourcePath": "/Users/guille/Documents",
      "destinationVaultId": "vault-uuid",
      "destinationVaultName": "TrueNAS Vault",
      "destinationFolder": "Backups/Documents",
      "mode": "backup",
      "lastFullSyncAt": "2026-12-24T18:25:00Z",
      "lastRun": {
        "runId": "run-uuid",
        "engine": "native",
        "startedAt": "2026-12-24T18:20:00Z",
        "finishedAt": "2026-12-24T18:25:00Z",
        "durationSeconds": 300.0,
        "status": "succeeded",
        "filesUploaded": 42,
        "filesDeleted": 0,
        "bytesUploaded": 10485760
      }
    }
  ],
  "activeRun": null
}
```

### Top-level fields

| Field | Type | Description |
|---|---|---|
| `schemaVersion` | integer | Always `1` for this contract. |
| `updatedAt` | string (ISO-8601 UTC) | When this snapshot was written. |
| `host` | string | Machine hostname. |
| `platform` | string | One of `macos`, `windows`, `linux`, `ios`, `android`. |
| `appVersion` | string | Human-readable app version (e.g. `"1.2.15 (140)"`). |
| `vaults` | array | Configured vaults (non-secret metadata and live state). |
| `sources` | array | Configured backup sources and their destination mapping. |
| `activeRun` | object or `null` | Present while a backup/sync run is in progress; `null` when idle. |

### `vaults[]` fields

| Field | Type | Description |
|---|---|---|
| `id` | string | Stable vault identifier (`VaultProfile.id`). |
| `name` | string | Display name of the vault. |
| `storageMode` | string | `"s3"` or `"local"`. |
| `endpoint` | string (optional) | S3 endpoint URL (scheme + host/path; never includes credentials). Omitted for local vaults. |
| `bucket` | string (optional) | S3 bucket name. Omitted for local vaults. |
| `prefix` | string (optional) | Normalized S3 prefix (if non-empty). Omitted for local vaults. |
| `localPath` | string (optional) | Local vault directory path. Omitted for S3 vaults. |
| `unlocked` | boolean | Whether the vault is currently unlocked. |
| `mounted` | boolean | Whether the vault is currently mounted in Finder / OS file browser. |
| `mountPath` | string (optional) | Local mount path when mounted. |
| `status` | string | Coarse state: `"locked"`, `"unlocking"`, `"unlocked"`, `"mounted"`, `"offline"`, or `"error"`. |

### `sources[]` fields

| Field | Type | Description |
|---|---|---|
| `id` | string | Stable backup source identifier (`BackupSource.id`). |
| `label` | string | Folder label used under `Backups/` (`vaultFolderName`). |
| `kind` | string | `"local"` or `"smb"`. |
| `sourcePath` | string | Local root path being backed up (or mounted path for SMB). |
| `smbServer` | string (optional) | SMB host name when `kind == "smb"`. |
| `smbShare` | string (optional) | SMB share name when `kind == "smb"`. |
| `destinationVaultId` | string (optional) | Resolved destination vault ID (`null`/omitted if no vault exists). |
| `destinationVaultName` | string (optional) | Display name of the destination vault (`null`/omitted if removed). |
| `destinationFolder` | string | Relative folder inside the vault, always `"Backups/<label>"`. |
| `mode` | string | Effective transfer mode: `"backup"` (additive) or `"sync"` (mirrors deletes under `destinationFolder`). |
| `lastFullSyncAt` | string (optional) | ISO-8601 UTC timestamp of the last full successful completion for this source. |
| `lastRun` | object (optional) | Summary of the most recent finished/failed/cancelled run that included this source. |

### `activeRun` fields

| Field | Type | Description |
|---|---|---|
| `runId` | string | Unique UUID for the in-progress run (matches the eventual `runs.jsonl` entry). |
| `startedAt` | string (ISO-8601 UTC) | When the run started. |
| `engine` | string | `"native"` or `"rclone"`. |
| `vaultId` | string | Destination vault ID. |
| `vaultName` | string | Destination vault display name. |
| `sourceIds` | array of string | Source IDs included in this run. |
| `mode` | string | `"backup"` or `"sync"`. |
| `phase` | string | Current phase (e.g. `"preparing"`, `"scanning"`, `"uploading"`, `"pruning"`, `"finishing"`, `"running"`). |
| `filesUploaded` | integer | Files uploaded so far. |
| `filesDeleted` | integer | Vault-only files deleted so far (Sync mode). |
| `bytesUploaded` | integer | Cleartext bytes uploaded so far. |
| `totalFiles` | integer (optional) | Total files to upload once scan completes. |
| `totalBytes` | integer (optional) | Total cleartext bytes to upload once scan completes. |

## `runs.jsonl` schema (`schemaVersion: 1`)

Each line is one compact JSON object terminated by `\n`, written when a backup run finishes, fails, or is cancelled:

```json
{"appVersion":"1.2.15 (140)","bytesUploaded":10485760,"destinationBucket":"cryptomako","destinationEndpoint":"https://s3.example.internal","destinationPrefix":"primary/","durationSeconds":300,"engine":"native","filesDeleted":0,"filesUploaded":42,"finishedAt":"2026-12-24T18:25:00Z","host":"mac-studio.local","platform":"macos","runId":"run-uuid","schemaVersion":1,"sources":[{"destinationFolder":"Backups/Documents","id":"source-uuid","kind":"local","label":"Documents","mode":"backup","sourcePath":"/Users/guille/Documents"}],"startedAt":"2026-12-24T18:20:00Z","status":"succeeded","vaultId":"vault-uuid","vaultName":"TrueNAS Vault"}
```

| Field | Type | Description |
|---|---|---|
| `schemaVersion` | integer | Always `1`. |
| `runId` | string | Unique UUID for the run. |
| `host` | string | Machine hostname. |
| `platform` | string | `"macos"`, `"windows"`, `"linux"`, `"ios"`, or `"android"`. |
| `appVersion` | string | App version string. |
| `engine` | string | `"native"` or `"rclone"`. |
| `startedAt` | string (ISO-8601 UTC) | Run start time. |
| `finishedAt` | string (ISO-8601 UTC) | Run completion time. |
| `durationSeconds` | number | Elapsed seconds (`max(0, finishedAt - startedAt)`). |
| `status` | string | `"succeeded"`, `"failed"`, or `"cancelled"`. |
| `vaultId` | string | Destination vault ID. |
| `vaultName` | string | Destination vault display name. |
| `destinationEndpoint` | string (optional) | S3 endpoint URL (no userinfo/secrets). |
| `destinationBucket` | string (optional) | S3 bucket name. |
| `destinationPrefix` | string (optional) | Normalized S3 prefix. |
| `sources` | array | Sources included: `{ id, label, kind, sourcePath, destinationFolder, mode }`. |
| `filesUploaded` | integer | Files uploaded during the run. |
| `filesDeleted` | integer | Vault-only files deleted during the run. |
| `bytesUploaded` | integer | Cleartext bytes uploaded during the run. |
| `error` | string (optional) | Redacted error summary when `status == "failed"`. |

## Update cadence, atomicity, and rotation

- **`status.json` updates** happen on app launch, vault add/edit/remove/lock/unlock/mount/unmount, backup source add/edit/remove/destination change, and backup run start/completion/failure/cancellation. Writes are never issued on every per-file transfer tick.
- **Atomic writes:** `status.json` is written to a temporary file in the same directory with mode `0600`, then atomically renamed into place so readers never observe truncated JSON.
- **Bounded rotation:** `runs.jsonl` is kept at mode `0600`. When the line count exceeds `1200`, it is atomically rewritten to retain the most recent `1000` lines.
- **Best-effort:** status file I/O must never fail a backup, unlock, or UI action. Errors are logged as warnings via `CMLog(category: "backup-status")`.

## Security and privacy

Neither `status.json` nor `runs.jsonl` may ever contain:

- Vault passwords or passphrases
- S3 access keys or secret keys
- Masterkeys, derived keys, or vault JWTs (`vault.cryptomator`)
- Share strings (`cryptomako-vault:1:...`) or SMB passwords
- Individual cleartext filenames inside backed-up folders

Error messages written to `error` are scrubbed with `LogRedaction.scrub(_:)` / `LogRedaction.describe(_:)` before persistence so quoted filenames, file paths, URL credentials, JWTs, AWS key IDs, and long opaque tokens are redacted.

## macOS implementation

- Models and writer live in `Sources/CryptoMakoShared/BackupStatusReport.swift` (`BackupStatusSnapshot`, `BackupStatusVault`, `BackupStatusSource`, `BackupStatusLastRun`, `BackupStatusActiveRun`, `BackupRunRecord`, `BackupStatusWriter`).
- `VaultAppModel` drives updates on startup, vault/source mutations, vault state transitions, and native or rclone backup lifecycle events.
