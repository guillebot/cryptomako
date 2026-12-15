# Windows parity handoff (branch windows/parity)

Status as of 2026-12-15 (America/Buenos_Aires). This branch has not been released and has no PR yet. It is handed to the CryptoMako Windows agent.
Goal: bring the Windows Desktop app up to macOS CryptoMako 1.2.3 (build 129), plus the 1.2.4 label tweak.

## Done (code on this branch)

- **Multiple vaults, all live at once** (`CryptoMako.App/VaultController.cs`, `MainViewModel.cs` rewrite)
  - One VaultController per vaults.json profile, each with its own session, status, probe, connectivity monitor and auto-unlock.
  - Selecting a vault no longer locks the others. The tray tooltip shows "N of M unlocked".
  - Vault #1 (UsesLegacyStorage) keeps the unsuffixed secrets, settings.json, Explorer account "default" and %LOCALAPPDATA%\CryptoMako\SyncRoot.
  - Other vaults use the ACCOUNT.<id> secrets, SyncRoot-<id>, account = id, and the Explorer name "CryptoMako - <Name>".
- **CfAPI per vault** (`ShellSyncRoot.cs`, `CloudFilesProvider.cs`, `ExplorerViewerController.cs`)
  - The orphan scrub skips other *live* sync roots, so connecting or locking one vault no longer unregisters another.
  - Hydrate and placeholder caches are scoped per sync root and session.
  - Write-backs that are in flight or failed are tracked (`PendingUploads`, `DirtyFiles`, `RetryDirtyUploads`).
- **Add Vault window** (`MainWindow.Vaults.cs`)
  - Open an existing vault (probed, and the password is checked before anything is saved), or Create New Vault.
  - Create New Vault only works on an empty location. It runs a write preflight first (`.cryptomako-write-check-<id>`, put and delete), and needs password + confirm (minimum 8) plus an unrecoverable-password warning.
  - It creates format 8 (scrypt N=2^15, AES key wrap, HS256 vault.cryptomator, encrypted empty root dirid.c9r), then verifies the vault through the normal unlock path.
  - Non-secret fields autosave to %APPDATA%\...\add-vault-draft.json.
  - New code: `VaultCreator.cs`, `AesKeyWrap.Wrap`, `MasterkeyFile.CreateJson`, `VaultJwt.Sign`, `AddVaultDraft.cs`.
- **Back Up Vault Key…** copies masterkey.cryptomator + vault.cryptomator into `CryptoMako-<vault>-key-backup-<date>` and reads them back to verify. It works while the vault is locked.
- **Readable S3 errors** (`S3Errors.cs`)
  - S3ObjectStore throws S3HttpException with the status, method, key and the parsed Code/Message.
  - A 404 means NoSuchKey unless the code is NoSuchBucket.
  - `S3ErrorExplainer` explains AccessDenied, SignatureDoesNotMatch, InvalidAccessKeyId, NoSuchBucket and clock skew. These explanations are used in the UI log and in Add Vault.
- **Per-vault checkboxes**: "Automatic connect / reconnect", and "Remove from this PC when locked" (vaults.json key `removeFromMacWhenLocked`, shared with macOS, off by default).
- **Remove from this PC when locked** (`LockRemoval.cs`, App.HandleLockRemovalAsync)
  - On lock it waits up to 45 s for uploads, retrying failed write-backs. If anything is still pending it asks: Keep Waiting / Lock Without Removing / Cancel Lock.
  - Then it locks, copies any unsynced files to Documents\CryptoMako unsynced\<vault> <time>, unregisters only that vault's root, and deletes SyncRoot(-id) together with its -dead-* and -removed-* leftovers.
  - Quit asks the same question (Quit Without Removing / Cancel Quit).
  - At launch it cleans vaults that start locked with the setting on.
- **Tray**: per-vault submenus (Unlock / Lock / Open in Explorer / Probe S3) and Lock All.
- **Vault tab**: Add Vault…, Back Up Vault Key…, Lock All, a per-vault state line, a secret key box with "Save secret key", and the label "Prefix / Access / ID" with the placeholder "access key ID" (the same wording is used in Add Vault).
- **Backups**: each backup source has a destination vault (`destinationVaultID`, the same key as macOS). There is a picker on the Backup tab. Sync runs one plan per unlocked destination and skips locked or removed destinations with a log line.
- Commit 517b8d0 (DisplayProgressPercent / FETCH_PLACEHOLDERS relist) was already in main, so there was nothing to fold in.

## Verified

- On monster (Windows 11, .NET SDK 8.0.428): Desktop builds in Release x64 with 0 errors.
- `dotnet test tests/CryptoMako.Vault.Tests` passes 204/204 (fixture made with linux `go run ./tools/mkfixture`).
- `scripts/publish-win-x64.ps1` publishes artifacts\desktop-win-x64 (241 files).
- A local build from this code was staged to install into %LOCALAPPDATA%\Programs\CryptoMako (the old folder is renamed to CryptoMako-backup-<timestamp>). Log: C:\Users\guill\cm-parity-build\install.log.

## Not verified by hand / left to do

1. **Manual UI pass on monster.** Nothing below has been checked by hand:
   - Add Vault (existing and new; S3 and local)
   - Lock with removal: the pending prompt, the unsynced copy, Explorer pin removal
   - two vaults connected at once in Explorer
   - tray submenus
   - Quit prompt and launch cleanup
   - that the taskbar and Alt-Tab show the window (IsShownInSwitchers=true is set explicitly)
2. **New unit tests still to write.** Planned:
   - S3ErrorExplainer sentences
   - S3ObjectStore 404 vs NoSuchBucket
   - VaultCreator: DirectoryObjectStore round-trip, refusal when not empty, write-check failure with a fake store
   - AesKeyWrap wrap/unwrap
   - MasterkeyFile.CreateJson unlock
   - LockRemovalCoordinator ordering
   - removeFromMacWhenLocked JSON default and round-trip
   - BackupSource.ResolveDestination
   - SyncRootRemoval.PreserveFiles / LeftoverDirs
   - VaultKeyBackup naming
3. **CLI**: no `create` / `backup-key` commands yet. VaultCreator / VaultKeyBackup are ready to wire in.
4. **Not built yet**:
   - The Add Vault draft does not restore the mode for a vault that was added through Save settings (vault #1 path).
   - Explorer viewers are keyed by controller object. If ReloadSettingsFromDisk rebuilds the controllers while a vault is connected, the old viewer stays until lock or quit.
5. **Release work**:
   - Bump the version (see the parent macOS release; Windows was meant to ship as 1.2.5 or later) in `windows/Directory.Build.props` / csproj as needed.
   - Update `windows/docs/parity.md`.
   - Open the PR, squash merge, then tag. release.yml builds the win-x64 zips + SHA256SUMS.
6. Line endings: some new or rewritten files are LF while older ones are CRLF. Normalize them if CI or style requires it.

## Build / test / publish on monster

```powershell
# fixture (gitignored): from linux/
go run ./tools/mkfixture -output ../fixtures/vault -password-file ../fixtures/PASSWORD
cd windows
dotnet build src/CryptoMako.Desktop -c Release -p:Platform=x64
dotnet test tests/CryptoMako.Vault.Tests/CryptoMako.Vault.Tests.csproj -c Release
powershell -ExecutionPolicy Bypass -File scripts/publish-win-x64.ps1   # -> artifacts/desktop-win-x64
```

To install locally:
1. Quit CryptoMako from the tray. Closing the window or taskkill without /F only hides it to the tray.
2. Rename %LOCALAPPDATA%\Programs\CryptoMako to CryptoMako-backup-<timestamp>.
3. Copy artifacts\desktop-win-x64 there and launch CryptoMako.Desktop.exe.

C:\Users\guill\cm-parity-build\install-local.ps1 does all of this once the process exits.
Note: C:\Users\guill\dev\cryptomako on monster is a separate, older checkout (feat/windows-smb-backup-sources, with stashes). It was not touched.
