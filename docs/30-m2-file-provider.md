# M2 — File Provider

Finder integration with remote-committed writes (create, edit, rename, move,
trash, delete). With a paid Apple Developer Team ID, signed builds unlock over
HTTPS S3 and mount under Finder → Locations. Releases ship as a notarized,
Developer ID signed DMG.

## Targets

The Xcode project is **generated**, not committed — `project.yml` is the source
of truth and `*.xcodeproj` is gitignored.

```bash
xcodegen generate
open CryptoMako.xcodeproj
```

| Target | Bundle ID | Sources |
|--------|-----------|---------|
| App `CryptoMako` | `net.gschimmel.cryptomako` | `Sources/CryptoMakoApp` |
| Extension `CryptoMakoFileProvider` | `net.gschimmel.cryptomako.FileProvider` | `Sources/CryptoMakoFileProvider` |
| App Group | `{TEAM_ID}.group.net.gschimmel.cryptomako` | entitlements use `$(AppIdentifierPrefix)` |

Both link the local SwiftPM products `CryptoMakoVault`, `CryptoMakoS3`, and
`CryptoMakoShared`. The extension sources are also a plain SwiftPM target so
`swift build` type-checks them without Xcode.

## Unsigned development (no Apple Developer Program)

A working Finder mount still needs a paid Team ID for App Groups. Ad-hoc signing
can register a domain that never serves files — see *What ad-hoc signing does
and does not buy* below. Without a team:

```bash
cryptomako fixture
export CRYPTOMAKO_PASSWORD="$(tr -d '\n' < fixtures/PASSWORD)"
cryptomako ls --local fixtures/vault --path / --recursive
cryptomako get --local fixtures/vault /hello.txt --output /tmp/hello.txt
```

The app itself is built only from the generated Xcode project (`Sources/CryptoMakoApp` is not a SwiftPM target, so there is no `swift run CryptoMako`). The window hides **Mount in Finder** when it is not running from a `.app` bundle.

`swift test` covers the vault, SigV4, identifier logic and the File Provider callbacks without any of this (`FileProviderExtensionTests`, added with the production review, drives item, enumerate, fetch, create, modify and delete against an in-memory vault). The opt-in end-to-end Finder harness is `scripts/finder-e2e.sh` (`CRYPTOMAKO_E2E=1`).

Compile check without a signing identity:

```bash
xcodebuild -project CryptoMako.xcodeproj -scheme CryptoMako \
  -configuration Debug -destination 'platform=macOS' \
  CODE_SIGNING_ALLOWED=NO build
```

## Host

The host is a real windowed app, not a hidden helper:

1. Choose **Local** or **S3** in the segmented control. For S3, set endpoint
   (HTTPS), region, bucket, **vault prefix**, and access key. The UI previews
   `{bucket}/{prefix}vault.cryptomator`. `VaultSettings.save()` writes both the
   app-group container (the only place the sandboxed extension can read) and
   `~/.config/cryptomako/poc.json` (CLI parity).
2. Secret key and vault password go to the Keychain via `CredentialStore`,
   `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly` in the data-protection Keychain, in a shared access group (never synced to iCloud; readable after the first unlock since boot so the extension can start before the GUI session).
   Never to `poc.json`.
3. Unlock in-process using the same `VaultSession` as the CLI, showing format,
   `cipherCombo`, `jti`, and the root ciphertext prefix.
4. **Mount in Finder** → `NSFileProviderManager.add(domain)`.
   Domain identifier is `cryptomako.<jti>` (one domain per vault). The display name
   is the vault name or its Name in Finder; macOS shows it as "CryptoMako - <name>"
   and the folder is `~/Library/CloudStorage/CryptoMako-<name>`.

## Extension (`NSFileProviderReplicatedExtension`)

| Method | Behavior |
|--------|----------|
| `item(for:)` | Root ↔ `.rootContainer`; `d:`/`f:` resolved via `VaultIndex` |
| `enumerator(for:)` | `VaultEnumerator` lists one directory through `CryptoMakoVault` |
| `fetchContents` | Downloads ciphertext, decrypts file-to-file, returns a `Progress` |
| create/modify/delete | Remote `putObject`/`deleteObject` only; fail closed if S3 put fails |

`contentVersion` is the S3 ETag: it changes exactly when the bytes change. Files
start dataless. Remote changes from other devices reach Finder through the
working set: the extension polls the folders Finder has listed
(`RemoteChangeTracker`, backing off while nothing changes) and reports adds,
edits, renames and deletes. A folder's `enumerateChanges` reports the same diff.
Every call checks the app's lock state first and refuses with
`notAuthenticated` while the vault is locked (fail closed).

Every async entry point returns a real `Progress` with a cancellation handler.
Without one the system can cancel a slow request out from under the extension.

## What ad-hoc signing does and does not buy

Measured on macOS 26.6 / Xcode 16.4 with zero signing identities, against an
ad-hoc signed build. The interesting part is how far it gets before failing.

Works ad-hoc, no Apple ID:

- Building and signing both the app and the `.appex`.
- `pluginkit` registration — the extension is listed under
  `com.apple.fileprovider-nonui`.
- `NSFileProviderManager.add(domain)` returns success.
- `getUserVisibleURL` returns a path, and macOS creates
  `~/Library/CloudStorage/CryptoMako-<domain>` next to Nextcloud and OneDrive.

Then it stops. The extension is never launched, so every request against that
folder hangs and `ls` eventually reports `fts_read: Operation timed out`. There
is no error, no crash report, and nothing in the log, because the domain and the
process that serves it are registered independently. **A domain that registers is
not evidence that anything works.**

Three separate requirements, each of which produces that same silent hang:

1. **The extension must be sandboxed.** `pluginkit` refuses to register an
   unsandboxed File Provider, while `add` keeps succeeding.
2. **`ENABLE_DEBUG_DYLIB` must be off.** Xcode 16 debug builds emit a stub
   binary plus `*.debug.dylib` and `__preview.dylib`; the system will not launch
   an appex in that shape. Now set in the base settings so it applies to signed
   debug builds too.
3. **The App Group must exist and be team-prefixed.** This is the hard stop.
   `com.apple.security.application-groups` fails the build with *"requires a
   provisioning profile"* even under `CODE_SIGN_STYLE: Manual` with an ad-hoc
   identity, and the group must carry the team prefix. Both shipping providers
   on a stock Mac confirm the shape: Nextcloud uses
   `NKUJUXUJ3B.com.nextcloud.desktopclient`, OneDrive
   `UBF8T346G9.OneDriveStandaloneSuite`.

There is no way to satisfy (3) without enrolling. (1) and (2) are already fixed
in the shipping configuration; an ad-hoc build configuration was tried and then
dropped, because one that registers a domain it cannot serve is a trap.

Useful commands while debugging this:

```bash
pluginkit -mv | grep -i cryptomako          # is the appex registered, and from where?
codesign -d --entitlements :- <path>.appex  # what did it actually get signed with?
log show --last 5m --predicate 'subsystem == "net.gschimmel.cryptomako"' --info --debug
```

## Status / remaining work

**Signing.** Set `DEVELOPMENT_TEAM` in `project.yml` and use an Apple Development
or Developer ID identity. `AppIdentifiers.appGroup` must be the literal
`{TEAM_ID}.group.net.gschimmel.cryptomako` (entitlements still use
`$(AppIdentifierPrefix)`).

**HTTPS.** Prefer TLS on the MinIO/S3 API port (same port, `https://`). The
sandboxed app and extension are ATS-constrained; the CLI can still use HTTP for
a local throwaway MinIO. Do not add `NSAllowsArbitraryLoads` without an explicit
decision; prefer host TLS or a narrow `NSExceptionDomains` entry.

**Notarization / distribution.** `scripts/make-release.sh` builds, signs with
Developer ID (hardened runtime), notarizes and staples the DMG; the Homebrew cask
points at it.

## Verification once signed

1. Unlock in the host app (S3 + HTTPS + correct prefix), then **Mount in Finder**.
2. `~/Library/CloudStorage/CryptoMako-<name>` lists the vault tree.
3. Opening a file hydrates it and the contents match `cryptomako cat`.
4. Writes succeed only after the remote PUT/DELETE succeeds; a failed upload stays pending in Finder and is never reported as done.


## Remote-only

The File Provider refuses Local storage mode. Durable writes are MinIO/S3 ciphertext only.
