# Changelog

## 1.2.19

### macOS
- Add SMB share (#171): checks that the server answers on port 445 before mounting and fails fast with a clear message when it doesn't; a wrong share name or rejected sign-in shows an error instead of opening Connect to Server; mounting runs off the main thread with a progress line and a working Cancel; a failed or cancelled add saves nothing. Sync-time remount also fails fast on a wrong share or unreachable server, and the Connect to Server wait is 40 s instead of 75 s.
- Release packaging (#171): make-release.sh notarizes and staples the app before building the final ZIP and DMG, then runs stapler validate on the app, the app inside the ZIP and the DMG.

## 1.2.18

### macOS
- Unlock prompt (#169): stays open and keeps what you typed when you switch apps, so you can copy the password and secret key from elsewhere.

## 1.2.17

### macOS
- Unlock fix (#167): the Unlock prompt now also asks for the S3 secret access key when it is missing (for example after the 1.2.15 Keychain bug deleted it), and after a failed unlock it asks for whatever is still missing instead of silently closing.

## 1.2.16

### macOS
- **Keychain hotfix:** fixed the v1.2.15 regression where CredentialStore.save()
  deleted the secret it had just saved, causing empty or unopenable Finder
  vaults, an unexpected password prompt and high fileproviderd CPU. Added
  regression tests. (#165)
- **VaultIndex error logging:** logs Keychain credential errors only when the
  failure state changes. (#165)
- **Finder sidebar naming note:** explains how Finder names a single vault versus
  two or more mounts, and why the .noindex suffix appears. (#165)
- **Backup status:** added the cross-platform backup status contract and the
  macOS status.json and runs.jsonl writer. (#164)

## 1.2.15

### macOS
- **Backup start & offline-launch reconnect race:** surfaced missing/locked
  session and source-preparation errors in `backupStartError` + `.error` logs
  instead of silently dropping backup groups; fixed the offline-launch
  reconnect race in `VaultController` so reconnect edges during a busy launch
  unlock are preserved; aligned Backup tab gates, rclone error handling, and
  `BackupSyncEngine` error logging. (#162)
- **File Provider remote-change ledger:** pinned top-level folders (such as
  `Backups/`) in `RemoteChangeLedger` and healed evicted folders when Finder
  opens them so large vaults no longer hide new top-level folders. (#158)
- **Security follow-ups & tooling:** failed directory listings on read errors
  (M3), prevented blind overwrites on version-0 metadata (M4), updated Keychain
  items in place (M5), fixed `LogRedaction` NSError handling, added `make run`,
  and documented security review decisions. (#154)

## 1.2.14

### macOS
- **Lock & Erase ("Leave no traces when locked"):** bounded File Provider
  stabilization waits with a non-blocking timeout and re-checked in-flight
  uploads so Lock & Erase no longer hangs or falsely reports pending changes
  when File Provider is busy. (#159)
- **Non-S3 HTTP 404 error reporting:** detect non-S3 404 responses (such as
  HTML pages or reverse-proxy errors) and surface the HTTP 404 status, server
  detail, and endpoint/proxy guidance instead of "cannot find d/". (#160)
- **Logging settings:** added on/off toggle and log level setting using the
  shared `logLevel` contract. (#152)
- **Security and reliability:** fail-closed production review fixes and content
  size checks (H2, H4). (#149, #151)

### Windows
- WinFsp Phase 1: ranged object reads and streaming chunked vault file reader. (#156)
- Multipart uploads for large backup files, XML body hash signing for
  `CompleteMultipartUpload`, persistent `app.log`, and Debug logs checkbox. (#147, #148)
- Single instance, reliable tray icon, non-blocking Explorer connect/unregister/delete,
  healthy sync root reuse, and `CryptoMako - <vault>` naming for vault #1. (#141, #142, #144, #146)

## 1.2.13

### macOS
- Finder: when macOS asks to create a folder that already exists in the vault,
  the pending item is linked to the existing remote folder instead of failing
  with "already exists". Before, such folders stayed pending uploads and their
  contents never appeared in Finder. A file with the same name is linked only
  when its content is identical; otherwise the conflict copy is kept. Remote
  content is never overwritten. (#138)
- The working set no longer asks macOS to re-import the vault while the vault
  is locked or an unlock failed. (#138)

### Windows
- Backup skips files that are already in the vault, saves the index during a
  run, and shows a saved-password hint. (#127)
- Share vault and Import vault using the `cryptomako-vault:1` format. (#129)
- Explorer vault names match macOS 1.2.12: the "Name in Finder" is used, the
  prefix is never doubled, and a hint is shown in settings and Add Vault. (#130)
- Large backup uploads no longer stop at a fixed 120 s limit; an upload is
  cancelled only when it makes no progress for 120 s. (#134)
- Explorer: opening a subfolder no longer fails with error 1921, and a provider
  handle leak is fixed. (#136)

## 1.2.12

### macOS
- Finder names: the Finder location uses the vault name, or the custom
  "Name in Finder", without a "CryptoMako - " prefix. macOS adds the app name
  in front, so the sidebar shows "CryptoMako - <name>" once instead of twice.
  A stored or imported leading "CryptoMako - " is stripped. The location is
  never named a bare "CryptoMako". Existing locations are renamed in place on
  the next unlock or mount, and domain identifiers stay the same. (#131)
- Imported vaults use their vault name in Finder. (#131)
- Hide from Spotlight: a per-vault setting, off by default. While it is on, the
  Finder location is registered with a `.noindex` suffix, which Spotlight skips.
  (#126)

### Windows
- List root / List recursive, and a UI that stays responsive during backup. (#108)
- The UI stays responsive during backup, with a UI stall watchdog. (#124)
- Not in 1.2.12, planned for 1.2.13: Windows share vault and import (#129),
  Explorer names (#130), backup skip parity (#127) and the large-file backup
  timeout fix (#134).

## 1.2.11

### macOS
- **Export Vault…**: saves a vault's connection settings, S3 secret key and
  vault password to an encrypted `.cryptomako-vault` file, protected by an
  export passphrase, after Touch ID or the login password. (#128)
- **Import Vault…**: adds a vault from an encrypted export file or a pasted
  `cryptomako-vault:1:` share string. The imported vault is always new and
  separate. (#128)
- **Share Vault…**: after Touch ID or the login password, shows the vault
  details, the share string and a QR code. Secrets stay masked until Reveal.
  Copied values are cleared from the clipboard after 60 seconds. (#128)
- Share format: [docs/vault-share-format.md](docs/vault-share-format.md).
