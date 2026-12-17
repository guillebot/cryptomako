# Product

CryptoMako presents Cryptomator format-8 vaults stored on S3 as plaintext, on macOS (this tree), Windows, Linux, iOS and Android. It is not a Cryptomator fork.

## Thesis

Decrypt inside CryptoMako (CLI, SwiftUI app, File Provider). Never expose **ciphertext** as a folder for Cryptomator desktop / FUSE-T / macFUSE to mount. Nested File Provider + FUSE under CloudStorage is a known Finder deadlock.

**Cleartext** macFUSE at `/Volumes/CryptoMakoSync` is in scope for backup/sync tools (rclone), separate from the Finder File Provider viewer. See `60-backup-fuse-rclone.md`.

## Naming

| Item | Value |
|------|--------|
| Product | CryptoMako |
| CLI | `cryptomako` |
| App | `CryptoMako` |
| Repo | `~/dev/cryptomako` / `github.com/guillebot/cryptomako` |
| Bundle ID | `net.gschimmel.cryptomako` |
| Extension | `net.gschimmel.cryptomako.FileProvider` |
| App Group | `{TEAM_ID}.group.net.gschimmel.cryptomako` |
| License | AGPLv3 |

## Locked rules

- Vault format **8** only; password unlock. Several vaults per install since 1.0.24, each with its own Finder location and Keychain items.
- **Host app GUI** (SwiftUI): Local vs S3 storage mode, edit connection config (including an explicit vault **prefix**), unlock, show status and a listing, Mount in Finder. Secrets stay in the window / Keychain, never in `poc.json`.
- Prefer **HTTPS** S3 endpoints for the sandboxed app and extension (ATS).
- Interop: anything written (M3) must open in stock Cryptomator and pass Directory Health Check with zero warnings.
- Secrets never on argv: `CRYPTOMAKO_PASSWORD`, `CRYPTOMAKO_SECRET_KEY` (Keychain in the app).
- DirId is the stable item id. Folder rename is O(1) (rewrite `dir.c9r`), not a prefix copy.
- Every content encrypt uses a fresh header and nonces. No ciphertext reuse on save.
- Remote changes are found by polling the folders Finder has listed (working set); there is no S3 changelog or sidecar index.

## Out of scope

Cryptomator Hub, keyfiles, vault formats 6/7, Mac App Store, byte-range streaming, file locking, `cloud-access-swift` as a dependency.
