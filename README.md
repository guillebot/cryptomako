# CryptoMako

<p align="center">
  <img src="docs/assets/brand/readme-hero.png" alt="CryptoMako — Cryptomator format-8 vault on any S3-compatible bucket" width="880"/>
</p>

<p align="center">
  <img src="docs/assets/brand/icon.png" alt="CryptoMako icon" width="128"/>
</p>

[![License: AGPL v3](https://img.shields.io/badge/License-AGPL%20v3-blue.svg)](LICENSE)
[![Platforms](https://img.shields.io/badge/desktop-macOS%20%7C%20Windows%20%7C%20Linux-black.svg)](https://github.com/guillebot/cryptomako)
[![Mobile](https://img.shields.io/badge/mobile-iOS%20%7C%20Android-lightgrey.svg)](https://github.com/guillebot/cryptomako-ios)
[![S3](https://img.shields.io/badge/storage-S3%20%2F%20MinIO-569A31.svg)](https://github.com/guillebot/cryptomako)
[![Cryptomator](https://img.shields.io/badge/vault-Cryptomator%20format%208-6B4EFF.svg)](https://cryptomator.org)
[![GitHub release](https://img.shields.io/github/v/release/guillebot/cryptomako?include_prereleases)](https://github.com/guillebot/cryptomako/releases)

**CryptoMako puts a [Cryptomator](https://cryptomator.org) format‑8 vault on any S3‑compatible bucket** — then unlocks it so you work with plaintext locally while the object store only ever sees opaque ciphertext (names and contents).

One vault format, one security model, across:

| Family | Where | Surfaces |
|--------|-------|----------|
| **Desktop (this repo)** | **macOS** (repo root), **Windows** (`windows/`), **Linux** (`linux/`) | App / CLI + viewer mount + **Backup Sync** for bulk |
| **iOS** | [guillebot/cryptomako-ios](https://github.com/guillebot/cryptomako-ios) | Sibling app |
| **Android** | [guillebot/cryptomako-android](https://github.com/guillebot/cryptomako-android) | Sibling app |

Not a Cryptomator fork — ciphertext stays on the bucket; decryption is in‑process. Licensed **AGPLv3** (including paid distribution).

## Release ([v1.2.15](https://github.com/guillebot/cryptomako/releases/tag/v1.2.15))

| Platform | Asset on the release |
|----------|----------------------|
| **macOS** | Notarized `CryptoMako-1.2.15.dmg` (also `CryptoMako-1.2.15.zip`). Install with Homebrew (below) or the DMG. |
| **Linux** | `cryptomako_1.2.15_amd64.deb`: CLI, FUSE mount and Backup Sync |
| **Windows** | `CryptoMako-1.2.15-win-x64-cli.zip`, `CryptoMako-1.2.15-win-x64-desktop.zip`, `SHA256SUMS-win-x64.txt` |

What changed in each release: [CHANGELOG.md](CHANGELOG.md).

### Install via Homebrew (macOS)

```bash
brew tap guillebot/cryptomako
brew install --cask cryptomako
brew upgrade --cask cryptomako   # later updates
```

Tap: [guillebot/homebrew-cryptomako](https://github.com/guillebot/homebrew-cryptomako). The cask also installs **macFUSE** (`depends_on cask: "macfuse"`), which only the optional Sync volume uses. The app weak-links macFUSE, so it starts and serves Finder vaults without it. To use the Sync volume, allow the macFUSE system extension once in System Settings > Privacy & Security. After an upgrade, quit and reopen CryptoMako so the new version runs.

```bash
# Linux
sudo dpkg -i cryptomako_1.2.15_amd64.deb
```

## What it does

| Capability | What you get |
|------------|----------------|
| **S3 vault** | Connect over **HTTPS** to AWS S3, MinIO, or any SigV4 S3 API. Vault objects live under a bucket prefix you choose; the bucket never sees cleartext names or contents. |
| **Cryptomator format 8** | Password unlock (macOS: `cryptolib-swift`; Linux/Windows: native format‑8 stacks). Vaults stay interoperable with stock Cryptomator. |
| **Viewer mount** | Browse + light create/delete: **Finder File Provider** (macOS), **CfAPI / Cloud Files** (Windows), **FUSE** (Linux). Fail‑closed remote writes. |
| **Backup Sync** | Bulk backup of large trees: walk → encrypt → put (parallel uplink), with optional bandwidth cap, proxy, and excludes (`node_modules`, `.git`, …). |

**Durable store = remote ciphertext only.** Local CloudStorage / hydrate / FUSE materialization is never treated as “backed up.”

## Desktop layout (this repository)

```text
cryptomako/
├── Sources/ … Support/ …     # macOS (Swift) — app, File Provider, CLI
├── linux/                    # Linux (Go) — CLI, FUSE, Backup Sync, .deb packaging
├── windows/                  # Windows (.NET 8) — CLI, WinUI desktop, CfAPI
└── fixtures/                 # Shared golden format‑8 vault
```

| OS | Tree | Viewer mount | Bulk path |
|----|------|--------------|-----------|
| macOS | repo root | Finder File Provider (+ optional macFUSE sync volume) | Backup Sync |
| Windows | `windows/` | Explorer CfAPI / Cloud Files | Backup Sync |
| Linux | [`linux/`](linux/) | FUSE (`mount`, default ro / optional `--rw`) | Backup Sync (`sync` / `sources`) |

See [`linux/README.md`](linux/README.md) for the Linux tree. The Windows tree (`windows/`) ships the CLI, the WinUI desktop app and the CfAPI Explorer mount. It is not needed for the Linux `.deb` or the macOS app.

## Architecture

![CryptoMako architecture: local folders, app, and viewer mount go through Cryptomator format 8 to an S3-compatible ciphertext bucket over HTTPS](docs/assets/architecture.png)

```mermaid
flowchart LR
  subgraph Local["Your machine"]
    UI["CryptoMako app / CLI<br/>Vault · Backup · Settings"]
    Mount["Viewer mount<br/>Finder FP · CfAPI · FUSE"]
    Sync["Backup Sync<br/>walk → encrypt → put"]
  end

  subgraph Vault["In-process Cryptomator format 8"]
    Lib["cryptolib / format 8"]
  end

  S3[("S3-compatible bucket<br/>HTTPS · ciphertext only")]

  UI --> Lib
  Mount --> Lib
  Sync --> Lib
  Lib -->|"SigV4 over HTTPS (TLS)"| S3

  Folders[("Local folders<br/>photos, repos, …")] --> Sync
```

### Roles (important split)

| Surface | Role |
|---------|------|
| **Backup Sync** | Bulk backup of large trees. Prefer this for multi‑GB / many-file jobs. |
| **Viewer mount** (Finder FP / CfAPI / FUSE) | Browse + small ad‑hoc transfers. Do **not** point rclone or bulk tools at the CloudStorage / hydrate path. |
| **Optional cleartext FUSE** (macOS macFUSE / Linux `mount`) | Tool‑friendly sync volume; still encrypts before remote put. |

## Security model (short)

- **Transport:** all S3 traffic is **HTTPS (TLS)**. Plain HTTP is rejected on supported paths.
- **At rest in the bucket:** data is **100% unrecognizable**. Neither file **contents** nor cleartext **names** appear in the object store — only Cryptomator ciphertext and encrypted directory layout (`d/…/*.c9r`, etc.).
- Masterkey material is encrypted; unlocking stays on your device.
- Secrets live in the Keychain / Credential Manager / env vars — **never** in `settings.json` / `poc.json` / `config.json`.
- Writes **fail closed** unless the remote object put/delete succeeds.

## Share, export and import a vault

- **macOS (1.2.11+):** **Share Vault…** shows the vault details, the `cryptomako-vault:1:` share string and a QR code, after Touch ID or the login password. **Import Vault…** accepts a pasted share string or an encrypted `.cryptomako-vault` file with its export passphrase. **Export Vault…** writes that encrypted file. See [docs/platforms/macos.md](docs/platforms/macos.md).
- **Android:** share vault (text and QR), and import by scanning a QR code or pasting the share string. See [docs/platforms/android.md](docs/platforms/android.md).
- **iOS:** **Share Vault…**, and **Add Vault** with **Scan Vault QR** or paste. See [docs/platforms/ios.md](docs/platforms/ios.md).
- **Windows (1.2.13+):** share vault and import from a share string. **Linux:** not yet.

The format is described in [docs/vault-share-format.md](docs/vault-share-format.md), with test vectors in [fixtures/vault-share/v1.json](fixtures/vault-share/v1.json). The feature comparison is in [FEATURE-MATRIX.md](FEATURE-MATRIX.md), and the changes are in [CHANGELOG.md](CHANGELOG.md).

## Sibling apps (mobile)

- **iOS:** [github.com/guillebot/cryptomako-ios](https://github.com/guillebot/cryptomako-ios)
- **Android:** [github.com/guillebot/cryptomako-android](https://github.com/guillebot/cryptomako-android)

Same format‑8 vault on the same bucket — unlock on phone or desktop interchangeably.

## macOS (this tree)

### Requirements

- macOS 14+
- Swift 5.10+ / Xcode 16+
- [xcodegen](https://github.com/yonaskolb/XcodeGen) (`.xcodeproj` is generated from `project.yml`)
- Apple Developer Program membership for File Provider + App Groups
- Docker optional (local MinIO via `./scripts/minio-up.sh`)
- macFUSE optional, only for the Sync volume. The app weak-links it (`-weak_framework macFUSE`) and `scripts/check-macfuse-weak-link.sh` fails a release that would hard-link it, so CryptoMako launches without macFUSE.

No AWS SDK: S3 is SigV4‑signed in‑process over an ephemeral `URLSession` (no `URLCache`). Dependencies: `cryptolib-swift`, `base32`, `swift-argument-parser`.

### Build

```bash
cd ~/dev/cryptomako
swift build
swift run cryptomako --help
swift test
make ci
make security   # Trivy, Grype, OSV, govulncheck, Gitleaks, Gosec
git config core.hooksPath .githooks   # once per clone; pre-push runs the gate

# Local vault, no S3:
swift run cryptomako fixture
export CRYPTOMAKO_PASSWORD="$(tr -d '\n' < fixtures/PASSWORD)"
swift run cryptomako ls --local fixtures/vault --path / --recursive

# Signed app + File Provider:
xcodegen generate
xcodebuild -project CryptoMako.xcodeproj -scheme CryptoMako \
  -configuration Debug -destination 'platform=macOS' build
open ~/Library/Developer/Xcode/DerivedData/CryptoMako-*/Build/Products/Debug/CryptoMako.app
```

### App tabs

1. **Vaults** — one card per remote vault (Local or S3): unlock, lock, mount, rename, Lock All, Add Vault. Each vault is its own Finder location.
2. **Backup** — Folder picker with a per-folder destination vault, Sync progress, live bandwidth.
3. **Settings** — HTTP(S) proxy, optional Sync Mbps cap, Sync path excludes.

S3 settings need endpoint, region, bucket, **vault prefix** (folder containing `vault.cryptomator`), and access key. Prefix example: `cryptomako-poc/`. Empty prefix = bucket root.

### CLI quick path

Config: `~/.config/cryptomako/poc.json` (and app‑group `settings.json`). No secrets in JSON:

```json
{
  "storageMode": "s3",
  "endpoint": "https://your-minio-host:9000",
  "region": "us-east-1",
  "bucket": "your-bucket",
  "prefix": "cryptomako-poc/",
  "accessKey": "your-access-key"
}
```

```bash
export CRYPTOMAKO_SECRET_KEY='...'
export CRYPTOMAKO_PASSWORD='your-vault-password'

swift run cryptomako unlock --prefix cryptomako-poc/
swift run cryptomako ls --prefix cryptomako-poc/ --path / -R
swift run cryptomako cat --prefix cryptomako-poc/ /hello.txt
```

### File Provider mount

After Unlock + **Mount in Finder**, each vault is its own Finder location. The Finder sidebar shows **CryptoMako - <name>**: macOS adds the app name, so CryptoMako registers only the vault name (or the optional **Name in Finder**) and strips a leading "CryptoMako - " so the prefix never appears twice. The CloudStorage folder is named the same way, without spaces:

```text
~/Library/CloudStorage/CryptoMako-Work      # a vault named "Work"
~/Library/CloudStorage/CryptoMako-Vault     # vault #1, whose vault name is "CryptoMako"
```

A location is never named a bare "CryptoMako". With **Hide from Spotlight** on, the name ends in `.noindex`. See [docs/platforms/macos.md](docs/platforms/macos.md).

### Leave no traces when locked (1.2.10+)

A per-vault setting, off by default (`removeFromMacWhenLocked` in `vaults.json`; it was called "Remove from Mac when locked" before 1.2.10). When that vault locks, because you clicked Lock, quit CryptoMako, or the Mac went to sleep, CryptoMako first waits for changes to finish uploading. Then it removes that vault's Finder location, which erases the downloaded copies, Finder's listings and Spotlight entries for that vault, and it also erases cached state, temporary files, transfer history and Quick Look thumbnails. A manual Lock asks first and lists what will be erased. Quit, sleep and launch clean-up do not ask. Uploads that are still pending are never dropped: if they don't finish, sleep and clean-up lock and keep them on the Mac and try the clean-up again later. Nothing is deleted from the bucket, and the next Unlock adds the location back. Some things are out of reach: copies already opened or exported to other apps, Time Machine backups or APFS snapshots, swap, and SSD wear-leveling. Use FileVault.

### Multiple vaults (1.0.24+)

- Vault profiles live in the app-group `vaults.json`. Each vault has its own File Provider domain (`cryptomako.<jti>`), Keychain items and state files (lock gate, Finder-permission refresh, backup index).
- Upgrading from a single-vault install turns the existing setup into vault #1 in place. It keeps the same settings, Keychain items, Finder domain, vault name ("CryptoMako", shown in Finder as "CryptoMako - Vault" since 1.2.12) and backup index, so nothing is re-entered, re-downloaded or re-uploaded. Only `vaults.json` is added; the 1.0.23 files are kept and still used.
- Finder names: at most 40 characters (letters, digits, spaces, `- _ . ( )`), can't start with a dot, and must be unique ignoring case and spaces (macOS drops spaces in the CloudStorage folder name).
- Rename re-registers the same domain with the new name; macOS renames the CloudStorage folder in place. Rename waits until no uploads or backups into that vault are running.
- CLI, Windows and Linux (1.2.0+) use the same profile model and name rules. Each platform migrates its existing single vault into vault #1 ("CryptoMako") on first run, idempotently and without re-entering credentials:
  - macOS CLI: `~/.config/cryptomako/vaults.json` (`cryptomako vaults list|add|remove|rename|use`, `--vault NAME`; `vaults list --app` shows the app's vaults read-only). Per-vault secrets: `CRYPTOMAKO_PASSWORD_<NAME>` / `CRYPTOMAKO_SECRET_KEY_<NAME>`, falling back to the unsuffixed variables.
  - Linux: `~/.config/cryptomako/vaults.json`, same commands and env vars; `cryptomako mount --vault NAME`.
  - Windows: `%APPDATA%\CryptoMako\vaults.json`; Desktop vault picker (New / Rename / Remove) and `cryptomako vaults …` / `cryptomako cred set password --vault NAME`. Secrets live in Credential Manager as `CRYPTOMAKO_PASSWORD.<id>` (vault #1 keeps the old accounts).
- Upload counts and status are per vault (vault cards, menu-bar vault submenus); the menu bar header shows the total across vaults.

### Create a new vault (1.2.0+)

In **Add Vault**, once the connection is filled in CryptoMako checks the prefix for `vault.cryptomator`. When nothing is there it offers **Create New Vault**: password + confirmation with a strength hint, and a warning that the password can't be recovered (use Back Up Vault Key afterwards). It writes a standard Cryptomator format-8 vault (`masterkey.cryptomator` with scrypt, signed `vault.cryptomator`, root `d/…/dirid.c9r`), refuses if any vault file already exists, never overwrites, then unlocks it to verify. CLI: `cryptomako create [--local DIR | S3 flags] [--add-as NAME]` (password from `CRYPTOMAKO_PASSWORD`, never printed).

### Backup destinations (1.2.0+)

Each Backup source row reads *source folder → vault* with a vault chip (bucket in secondary text) and a warning when that vault is locked or was removed; sources pointing at a removed vault are skipped, not silently redirected. **Backup all** confirms the plan (which source goes to which vault) and progress lines show the destination.

### Back up a vault key (1.1.0+)

**Back Up Vault Key…** (in a vault card's "…" menu and in the menu bar) copies that vault's `masterkey.cryptomator` and `vault.cryptomator` from the vault root into a new folder named `CryptoMako-<vault name>-key-backup-<yyyy-MM-dd>`. The files are copied byte for byte and never decrypted, they get owner-only permissions (0600, folder 0700), and an existing backup is never overwritten. The files are useless without the vault passphrase. If both this copy and the copy in the bucket are lost, the vault's data is lost.

See [docs/30-m2-file-provider.md](docs/30-m2-file-provider.md) and [docs/60-backup-fuse-rclone.md](docs/60-backup-fuse-rclone.md).

## Linux (`linux/`)

Go CLI + FUSE cleartext mount + Backup Sync. Shared `fixtures/` golden vault.

```bash
cd linux
go test ./...
go build -o cryptomako .
# or: ./packaging/build-deb.sh  →  sudo dpkg -i packaging/dist/cryptomako_*.deb
```

Details: [`linux/README.md`](linux/README.md).

## Windows (`windows/`)

.NET 8 CLI, WinUI desktop app (Vault / Backup / Settings + tray), and Explorer **CfAPI** viewer mount, plus Backup Sync. HTTPS‑only S3; secrets via env / Credential Manager — never JSON. Build from that tree with the .NET 8 SDK (`dotnet build` / `dotnet test`). Windows CLI and desktop zips ship on every release, for example [v1.2.13](https://github.com/guillebot/cryptomako/releases/tag/v1.2.13). Platform notes: [docs/platforms/windows.md](docs/platforms/windows.md).


## Brand

Canonical mark (all platforms): [`docs/assets/brand/`](docs/assets/brand/) — app icons, menu-bar / tray templates, Linux desktop, favicon, and README hero. Sibling iOS/Android apps should reuse this pack.

## Documentation

| Doc | Contents |
|-----|----------|
| [docs/00-product.md](docs/00-product.md) | Thesis, naming, out of scope |
| [docs/10-m0-fixture.md](docs/10-m0-fixture.md) | MinIO + Cryptomator fixture |
| [docs/20-m1-cli.md](docs/20-m1-cli.md) | CLI contract |
| [docs/30-m2-file-provider.md](docs/30-m2-file-provider.md) | Finder extension |
| [docs/40-m3-writes.md](docs/40-m3-writes.md) | Writes + Cryptomator health check |
| [docs/50-security.md](docs/50-security.md) | Secrets, logging, threat model |
| [docs/logging.md](docs/logging.md) | Log level setting (all platforms), what may be logged |
| [docs/60-backup-fuse-rclone.md](docs/60-backup-fuse-rclone.md) | Backup Sync vs Finder |
| [docs/architecture/overview.md](docs/architecture/overview.md) | Modules, unlock, listing |
| [docs/vault-share-format.md](docs/vault-share-format.md) | `cryptomako-vault:1:` share string and `.cryptomako-vault` export file |
| [docs/platforms/](docs/platforms/) | Per-platform notes: [macOS](docs/platforms/macos.md), [Linux](docs/platforms/linux.md), [Windows](docs/platforms/windows.md), [iOS](docs/platforms/ios.md), [Android](docs/platforms/android.md) |
| [FEATURE-MATRIX.md](FEATURE-MATRIX.md) | Which feature ships on which platform |
| [CHANGELOG.md](CHANGELOG.md) | Changes per release |
| [linux/README.md](linux/README.md) | Linux CLI / FUSE / `.deb` |
| [BREAK_GLASS.md](BREAK_GLASS.md) | Emergency wipe |

## License

[GNU Affero General Public License v3.0](LICENSE). You may charge for copies or access; recipients retain AGPL rights to corresponding source and to run modified versions. CryptoMako links [`cryptolib-swift`](https://github.com/cryptomator/cryptolib-swift) on macOS (also AGPLv3) — compatible while CryptoMako stays AGPL.

## Identifiers (macOS)

| Item | Value |
|------|--------|
| Bundle ID | `net.gschimmel.cryptomako` |
| Extension | `net.gschimmel.cryptomako.FileProvider` |
| App Group (runtime) | `{TEAM_ID}.group.net.gschimmel.cryptomako` |
| Keychain service | `net.gschimmel.cryptomako` |
