# CryptoMako for macOS

Version 1.2.14 (build 139). Requires macOS 14 (Sonoma) or later.

## Install and update

- Homebrew: `brew tap guillebot/cryptomako && brew install --cask cryptomako`.
  Update with `brew upgrade --cask cryptomako`, then quit and reopen
  CryptoMako so the new version runs (Homebrew replaces the app but doesn't
  restart a running copy).
- Or the notarized DMG on [Releases](https://github.com/guillebot/cryptomako/releases).

**macFUSE.** The cask installs macFUSE as a dependency. Only the optional Sync
volume (`/Volumes/CryptoMakoSync`) uses it. CryptoMako weak-links macFUSE, so
the app starts and serves Finder vaults when macFUSE is missing. Before that
change, the app would not launch without macFUSE ("Library not loaded:
macFUSE.framework"). To use the Sync volume, allow the macFUSE system extension
once in System Settings > Privacy & Security.

Vaults appear in Finder under Locations through the File Provider extension.
Each vault has its own card in the CryptoMako window, its own Keychain items
and its own Finder location.

## Share Vault…

**Share Vault…** is in the vault card's ellipsis menu and in the vault details.
macOS asks for Touch ID or your login password first. It then opens a window
that shows:

- the vault details as text, each with a copy button: name, endpoint, region,
  bucket, prefix, path style, access key ID, S3 secret key and vault password.
  The secret key and the vault password stay masked until you click **Reveal**.
- the share string, which starts with `cryptomako-vault:1:`, with a copy button
- a QR code of the share string

Anything copied from this window is cleared from the clipboard after 60 seconds,
unless you copied something else in the meantime. The window closes when the
vault locks, the screen locks or the Mac sleeps.

Anyone who sees or scans the share string or the QR code can open the vault.
The share string is not encrypted.

## Import Vault…

**Import Vault…** is in the Vaults header and on the empty-vaults screen. You
can import in two ways:

- **A pasted share string.** Paste a `cryptomako-vault:1:` string into the text
  field and click Import.
- **An encrypted export file.** Choose a `.cryptomako-vault` file and enter its
  export passphrase.

The import always creates a new vault with a new id, stored in its own Keychain
items. It never reuses the legacy Keychain names of a vault migrated from the
single-vault app. If the name is already used, a number is added ("Name 2").
A wrong passphrase, or a damaged file or string, imports nothing.

## Export Vault… (encrypted file)

**Export Vault…** is in the vault card's ellipsis menu and in the vault details.
After Touch ID or your login password, it asks for an export passphrase, entered
twice, and saves a `.cryptomako-vault` file. The file holds the vault's name,
Finder name, connection settings, S3 secret key and vault password, encrypted
with PBKDF2-HMAC-SHA256 (600,000 iterations) and AES-256-GCM. No plaintext
secret is written to disk. It works for the legacy vault too. On another Mac,
use **Import Vault…** and the same passphrase.

Format details: [docs/vault-share-format.md](../vault-share-format.md). Test
vectors: [fixtures/vault-share/v1.json](../../fixtures/vault-share/v1.json).

## Finder names (1.2.12)

- The Finder sidebar shows each vault as **CryptoMako - <name>**. macOS puts the
  app name in front, so CryptoMako registers only the name itself.
- By default the name is the vault name. A vault named "CryptoMako" (the vault
  migrated from the single-vault app) shows as "CryptoMako - Vault".
- **Name in Finder** (optional, in Add Vault and Edit Connection) sets a
  different name. A leading "CryptoMako - " is dropped, so the prefix is never
  shown twice.
- Renaming a vault in the app renames its Finder location in place. The
  location's identifier stays the same.
- An imported vault uses its vault name, and never shows a bare "CryptoMako".
- After upgrading to 1.2.12, existing locations get the new name on the next
  unlock or mount.

## Hide from Spotlight (1.2.12)

**Hide from Spotlight** is a per-vault setting, off by default. While it is on,
the vault's Finder location is registered with a name ending in `.noindex`, so
Spotlight does not index the vault or anything inside it. Finder shows the
`.noindex` suffix in the location name. Turning it off restores the normal
name. Nothing in the bucket changes.

## Leave no traces when locked (1.2.10)

A per-vault setting in the vault's settings, off by default. It is stored as
`removeFromMacWhenLocked` in `vaults.json`, the key the older "Remove from Mac
when locked" setting used, so a vault that had that setting on keeps it.

When the vault locks (Lock, quitting CryptoMako, or the Mac going to sleep):

1. CryptoMako waits for changes to finish uploading: up to 45 seconds for Lock
   and quit, 15 seconds before sleep.
2. It locks the vault, then removes only that vault's Finder location. macOS
   erases the downloaded copies, Finder's listings and Spotlight entries for it.
   CryptoMako also erases its cached state, temporary files, transfer history
   and Quick Look thumbnails for that vault.

A manual Lock asks first and lists what will be erased. Quit, sleep and launch
clean-up don't ask. If uploads are still pending after the wait, Lock and quit
ask what to do. Sleep and clean-up lock and keep the changes on the Mac, and try
the clean-up again later. Pending changes are never dropped. Nothing is deleted
from the bucket, and the next Unlock adds the Finder location back.

Some copies are out of reach: files already opened, shared or exported to other
apps; Time Machine backups and APFS snapshots taken while files were
downloaded; swap; and SSD wear-leveling. Use FileVault.

## Finder folder that already exists (1.2.13)

When macOS asks to create a folder that already exists in the vault (for
example after a re-import while the vault was locked), CryptoMako links the
pending item to the existing remote folder instead of failing with "already
exists". A file with the same name is linked only when its content is
identical; otherwise a conflict copy is kept. Remote content is never
overwritten.

## Logging (next release after 1.2.13)

**Settings → Logging** has a **Write diagnostic logs** switch and a **Level** picker (Errors, Warnings, Info, Debug). The default is Warnings. The setting is stored as `logLevel` in the app-group `app-preferences.json`. The app, the Finder (File Provider) extension, the Sync volume and the CLI read it live, so a change applies within about 2 seconds without relaunching anything.

Entries go to the macOS unified log under subsystem `net.gschimmel.cryptomako`. You can view them in Console or with `log stream --predicate 'subsystem == "net.gschimmel.cryptomako"' --level debug`. **Export Logs…** saves the last 24 hours to a text file you choose, and **Open Console** opens Console. File names, paths, keys, tokens and passwords are not logged in the clear at any level. Private values show as `<private>` or a hash, including in exports.

The shared contract for all platforms is in [../logging.md](../logging.md).
