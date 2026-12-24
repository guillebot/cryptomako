# Security review, December 2026

Scope: the macOS app, the File Provider extension, the CLI, the shared Swift packages
(CryptoMakoVault, CryptoMakoS3, CryptoMakoShared), the Linux Go build (`linux/`) and the
release and CI configuration in this repository, at v1.2.13 (build 138) plus open PRs
#145 and #149. `windows/` and the iOS and Android repositories belong to their own
reviews.

Date: 2026-12-17. The tools ran on a MacBook (macOS 27.3, Swift 6.4.4, Go 1.27.4/1.27.5).

## Summary

| Severity | Open | Fixed | Accepted or planned |
|---|---|---|---|
| Critical | 0 | 0 | – |
| High | 0 | 3 (H1, H2, H4) | 1 (H3, planned for 1.3.0) |
| Medium | 0 | 5 (M1–M5) | 3 (M6, M7, M8 accepted) |
| Low | 4 (L3, L4, L6, L7) | 3 (L1, L2, L5) | – |
| Info | 6 | – | – |

Status as of 2026-12-17. Fixes landed in #149, #151 and #152, and the M3, M4 and M5
follow-ups are in the follow-up PR. See "Decisions (2026-12-17)" below.

Nothing here was exploitable from the network without control of the S3 bucket or the Mac. The
threat model treats the bucket as untrusted ([50-security.md](50-security.md)). The most
important findings involve a damaged or hostile bucket: H1 could delete the whole vault, and H4
could crash the File Provider. In both, a failed local write could also be reported as success.

## Scanner results

| Tool | Target | Result |
|---|---|---|
| trivy 0.77.0 `fs` (vuln, secret, misconfig) | repository | 0 vulnerabilities, 0 misconfigurations; 6 MEDIUM "jwt-token" secrets, all `fixtures/interop/*/vault/vault.cryptomator` test vault configs (I1) |
| trivy `config` | `linux/Dockerfile` | 0 misconfigurations (pinned digests, non-root user, HEALTHCHECK) |
| trivy `image` | `linux/Dockerfile` image | not run locally (Docker daemon not running); CI runs it on every PR |
| syft 1.57.2 → grype 0.122.1 | SBOM of the repository | 2 Critical, 13 High, 5 Medium, 1 Low, **all** in Go stdlib 1.27.1 inside `linux/cryptomako`, an untracked binary built locally on 2026-09-25 that is not shipped (I2). Swift and Go modules: none |
| osv-scanner 2.7.1 | `Package.resolved` (cryptolib-swift 1.1.0, swift-argument-parser 1.8.2, base32 0.9.0) | no issues |
| osv-scanner | `linux/go.mod` | no issues (GO-2026-5932 ignored as before: unreachable openpgp) |
| govulncheck v1.9.0 | `linux/` with Go 1.27.4 | **4 reachable stdlib vulnerabilities** (GO-2026-7038 encoding/json, GO-2026-7049/7051 net/http, GO-2026-7052 http2), all fixed in Go 1.27.5 (H2). With `toolchain go1.27.5`: 0 |
| GitHub advisories + NVD | the three Swift dependencies | no advisories for cryptolib-swift, swift-argument-parser or Base32. NVD lists Cryptomator CVEs from 2026 (see "Cryptomator CVEs" below); none apply |
| cryptolib-swift releases | changelog | 2.0.0 and 3.0.0 fix I/O failures reported as success and crashes on truncated or malformed input (H3/H4) |
| gitleaks 8.30.1 `git` | 328 commits | no leaks |
| gitleaks `dir` | working tree | 111 hits, none tracked: 109 are cryptolib-swift test vectors in `.build/`, `.derivedData-dev/` and `release/dist/` checkouts, 1 is the gitignored `fixtures/vault/`, 1 is the gitignored `.grafana-sa-token` (I3) |
| gosec (local, 2026-12-17) | `linux/` (50 files, 9,674 lines) | 26 findings (4 HIGH, 22 MEDIUM), all triaged as not exploitable: see "gosec triage" below |
| trivy `image` (2026-12-17) | `linux/Dockerfile` image | not run: Docker is not running on the MacBook, and we did not start it. CI runs it on every PR |

## High

### H1: a recursive delete followed an unauthenticated `dir.c9r` (fixed, #149)

`dir.c9r` holds the child directory ID in plain text with no MAC (format 8). A bucket that
rewrites it to `""` (the root) or to an ancestor's ID makes a Finder delete of that folder
recurse into the root, deleting the whole vault, or loop forever.
**Fix:** `deleteDirectory` refuses a root ID or an ID already on the path
(`VaultError.invalidPath`). Tests: `testRecursiveDeleteRefusesAFolderPointingAtTheRoot`,
`testRecursiveDeleteStopsOnADirectoryCycle`, `testRootNodeIsNeverDeleted`.

### H2: local Linux builds used a Go stdlib with reachable vulnerabilities (fixed, this PR)

`go.mod` said `go 1.27.2` with no toolchain line. CI, the Dockerfile and the release pin Go
1.27.5, but a local `go build` or `govulncheck` used whatever Go was installed (1.27.4 here).
That version has 4 reachable stdlib issues in net/http, http2 and encoding/json, which
`config.ParseAppPreferences` and the sync state reach.
**Fix:** `toolchain go1.27.5` in `linux/go.mod`. govulncheck now reports 0.

### H3: cryptolib-swift is two major versions behind (planned for 1.3.0)

CryptoMako pins `cryptolib-swift` `.upToNextMinor(from: "1.1.0")` (May 2022). 2.0.0 (2026-10-13)
and 3.0.0 (2026-10-18) fix:

- read, open and write failures during content encryption or decryption being reported as success
- a crash when decrypting truncated ciphertext
- `MasterkeyFile` crashing on malformed input; scrypt parameters that aren't a power of 2 or exceed the memory limit are now rejected
- a crash in `calculateCleartextSize` for negative sizes
- key material not wiped after use

H4 below closes the two content issues in CryptoMako itself. The upgrade is still the right fix,
but it changes `encryptContent`/`decryptContent` to `async`, makes
`Masterkey.createFromRaw` throw and removes Base32. That ripples through the sync helpers
`VaultFixture.create`, `encryptSmall` and `decryptSmall` and their callers. It needs a dedicated
PR plus an interop run against the other platforms' fixture vaults (`fixtures/interop/`).
`ScryptPolicy` already bounds scrypt costs before `MasterkeyFile` runs, so the malformed-masterkey
crash would take a corrupt file that passes those bounds.
**Recommendation:** upgrade to 3.x in the next minor release (1.3.0).

### H4: truncated content could crash the extension or be reported as success (fixed, this PR)

With cryptolib-swift 1.1.0, `OutputStream.write` results are ignored and short reads are
accepted. A disk-full error while encrypting therefore uploads a truncated ciphertext as a
successful save; an edit overwrites the remote file with it. A truncated or hostile object
(shorter than the 68-byte header, or a last chunk shorter than nonce + tag) can crash the
decrypting process.
**Fix:** `ContentSizeCheck` (`Sources/CryptoMakoVault/ContentSizeCheck.swift`). Every content
encrypt checks the ciphertext has exactly `header + calculateCiphertextSize(clearSize)` bytes
and that the source didn't change meanwhile. Every decrypt refuses a ciphertext size that no
valid file can have before decrypting, and checks the cleartext size afterwards. A partial
output is deleted, and the error is `VaultError.corruptContent`. A last chunk of exactly
nonce + tag (zero cleartext bytes, which stock Cryptomator writes for an empty file such as the
root `dirid.c9r`) stays valid. Tests: `ContentSizeCheckTests` (6); full suite 543 tests, 0 failures.

## Medium

### M1: partial S3 listings were accepted (fixed, #149)
A truncated ListObjectsV2 page without a continuation token returned a partial listing, so items
vanished from Finder. A repeated token looped forever. A non-HTTP response counted as success.
All three now fail closed.

### M2: write and delete ordering could hide data (fixed, #149)
A shortened file's `name.c9s` was deleted before its `contents.c9r`, so a failed delete hid the
ciphertext from every listing. A new folder's `dir.c9r` was written in parallel with its
`dirid.c9r`. Now `dir.c9r` goes last on create, contents go first on delete, and sibling keys
replace only the last path component.

### M3: a transient error while reading `dir.c9r` or `name.c9s` hides an entry (fixed, follow-up PR)
`VaultSession.list` uses `try?` for those reads, so one failed GET drops the folder from that
listing. The working-set diff can then report it as deleted, and Finder removes its local copies.
Nothing in the bucket is lost, and pending uploads stay with fileproviderd, but the folder
disappears until the next poll.
**Recommendation:** treat a transport error there as a listing failure (throw), and keep
`try?` only for `notFound`. This changes Finder-visible behavior during outages, so it should
go in its own PR with tests.

### M4: an edit with an unknown base version overwrites without a condition (fixed, follow-up PR)
`modifyItem` uses `If-Match` only when the base `contentVersion` is a real ETag. For "0" or empty
it uploads unconditionally, so an edit can overwrite another device's newer upload.
**Recommendation:** use `.ifMatch` with the ETag from a fresh listing when the system's base
version is unknown, or save a conflict copy.

### M5: `CredentialStore.save` deletes before it adds (fixed, follow-up PR)
If `SecItemAdd` fails, for example with interaction not allowed, the old secret is already
gone. **Recommendation:** `SecItemUpdate` first, then `SecItemAdd` on `errSecItemNotFound`.
This needs a signed build to test the access-group path; left for a dedicated PR.

### M6: the host app is not sandboxed and disables library validation (accepted by Guillermo, 2026-12-17)
This is needed for macFUSE (signed by another team) and Homebrew `rclone`. The hardened runtime
still blocks `DYLD_*` variables, and the File Provider extension is sandboxed and keeps library
validation. **Recommendation:** keep the macFUSE code in a separate helper later, so the main
app can drop `disable-library-validation`.

### M7: GitHub Actions are pinned to tags, and release has a workflow-wide write token (accepted by Guillermo, 2026-12-17)
`actions/checkout@v4`, `setup-go@v5`, `setup-dotnet@v4`, `anchore/scan-action@v6`,
`codeql-action@v3` and `upload-artifact@v4` are mutable tags. Only trivy-action is pinned to a
SHA. `release.yml` sets `permissions: contents: write` for every job.
**Recommendation:** pin every action to a commit SHA (Dependabot keeps them current), and grant
`contents: write` only to the job that uploads release assets.

### M8: the share string carries both secrets in clear (accepted by Guillermo, 2026-12-17)
`cryptomako-vault:1:` and its QR code hold the S3 secret key and the vault password. Mitigations
are in place: Touch ID or the login password before showing it, masked until Reveal, clipboard
cleared after 60 s, and the window closes on lock, screen lock or sleep. The encrypted
`.cryptomako-vault` export file is the safe way to store or send a vault.

## Low

- **L1 (fixed, #149):** `VaultExportFile.seal` ignored the `SecRandomCopyBytes` status, so a failure could seal with an all-zero salt.
- **L2 (fixed, #149):** share import accepted `http://` endpoints and endpoints with userinfo. Connections already refused them; import now does too.
- **L3:** the File Provider always uses path-style S3 and ignores `pathStyle: false`. This is documented, and it fails closed: the vault doesn't connect.
- **L4:** `VaultSession.metricsVaultID` is a mutable `var` on an `@unchecked Sendable` class. It is set once right after unlock; make it `let` or lock it.
- **L5 (fixed, #152):** some logs use `privacy: .public` for `String(describing: error)`, which can carry a file path. These now go through `LogRedaction.describe(error)`, which scrubs the error message and its underlying errors directly (not `String(describing:)`, whose ASCII quotes could let a quoted file name through).
- **L6:** `VaultFuseBridge` blocks a macFUSE thread on a semaphore while async work runs. This is safe on macFUSE's own threads, but it would deadlock if ever called from the Swift cooperative pool.
- **L7:** the CSR and Developer ID certificate are committed under `release/`. Both are public material (no private key), so this is informational.

## Info

- **I1:** the trivy "jwt-token" hits are signed test vault configs. They are MEDIUM, below the CI gate (HIGH+). Add them to `.trivyignore` with a reason if the noise bothers.
- **I2 (resolved 2026-12-17, binary deleted):** `linux/cryptomako` was an untracked September build (Go 1.27.1) on the MacBook. grype's Critical and High findings are all in it. Delete it or rebuild it; it is not in git or any release.
- **I3:** `.grafana-sa-token` sits in the repository folder. It is gitignored and was never committed (gitleaks history is clean). Moving it out of the repository folder removes the risk of a future `git add -f`.
- **I4:** `package-lock.json` is empty (0 packages); osv-scanner exits 128 on it. Remove it, or keep it out of scans.
- **I5:** the app target (`Sources/CryptoMakoApp`, about 13k lines) is built only by Xcode, so `swift test` coverage doesn't include it. The CLI has no tests.
- **I6:** `osv-scanner.toml`'s GO-2026-5932 ignore is reported as unused when scanning `Package.resolved`. This is expected: it applies to `linux/go.mod`.

## Decisions (2026-12-17)

Guillermo decided on the open items on 2026-12-17:

- **H3:** upgrade cryptolib-swift to 3.x in **1.3.0**. The async API change touches every content path. Until then, `ContentSizeCheck` (H4) covers the two content failure modes.
- **M3, M4 and M5:** fix them, done in the follow-up PR:
  - **M3:** `dir.c9r`, `symlink.c9r`, `name.c9s` and `contents.c9r` reads now go through `getIfPresent` and `headIfPresent`. Only "not found" skips an entry; any other error fails the listing, so Finder keeps its items instead of seeing them deleted.
  - **M4:** for an edit with base version "0" or empty, the extension first checks whether the object exists. If it is missing, the upload uses `If-None-Match`. If it exists, the edit is a conflict: the server copy stays and ours is saved as a conflict copy. If the check fails, the edit fails and nothing is overwritten.
  - **M5:** `CredentialStore.save` calls `SecItemUpdate` first and `SecItemAdd` only on `errSecItemNotFound`, then updates again if the add returns `errSecDuplicateItem`. Old classic copies are removed only after the new value is stored. A failed update deletes nothing.
- **M6, M7 and M8:** accepted as they are, with the mitigations and recommendations above.
- **I2:** the stale `linux/cryptomako` binary was deleted from the MacBook. It was never tracked.
- **I3:** `.grafana-sa-token` stays where it is (gitignored, never committed).

## gosec triage (2026-12-17)

gosec found 26 issues in `linux/`: 4 HIGH and 22 MEDIUM. None needs a code change:

| Rule | Count | Where | Verdict |
|---|---|---|---|
| G404 weak random (HIGH) | 1 | `internal/s3/client.go` retry backoff | Jitter on a retry delay, not a secret. `math/rand` is correct here |
| G101 hardcoded credentials (HIGH, low confidence) | 3 | `internal/config` | Names of environment variables (`CRYPTOMAKO_PASSWORD`, `CRYPTOMAKO_SECRET_KEY`, `CRYPTOMAKO_PROXY_PASSWORD`), not values |
| G401 / G505 SHA-1 | 3 | `internal/vault/cryptor.go` | Cryptomator format 8 requires SHA-1 for dir-id hashing and `.c9s` name shortening. It is not used for integrity |
| G401 / G501 MD5 | 4 | `internal/vault/conflict.go`, `internal/s3/s3test/server.go` | S3-style ETag comparison and a test server; not used for security |
| G304 file path from variable | 8 | config, FUSE and temp-file code | Paths come from the user's own config and the FUSE mount; it is a local CLI with no privilege boundary |
| G301 directory permissions | 7 | config, sync-state and local-vault directories, and the fixture tool | Created 0o755. Secrets come from the environment and are not stored in these directories, and local vault contents are ciphertext. Tightening them to 0o700 is optional hardening (Low) |

CI's gosec step still skips on Go 1.27 export data (gosec v2.29.0), and CodeQL covers Go there.

## Areas reviewed with no finding

- **Crypto.** Format 8 with `cryptolib-swift` (AES-SIV names, AES-GCM or CTR+HMAC content).
  - The JWT is decoded unverified only to read `format`. The masterkey is always `masterkey.cryptomator`, never a path from `kid`. The HMAC signature is verified before `cipherCombo` or `shorteningThreshold` are used.
  - scrypt cost is bounded before unlock (`ScryptPolicy`).
  - Wrong password and corrupt vault give the same error.
  - Export file: PBKDF2-HMAC-SHA256, 600,000 iterations (100k–10M accepted on read), 16-byte random salt, AES-256-GCM with the canonical header as AAD, 1 MB size cap.
- **TLS.** Production S3 clients accept only `https` and reject URL userinfo. A plain-HTTP session exists only in DEBUG builds when a test injects one. The default system trust evaluation is used: no custom `URLSessionDelegate` trust handling, no `NSAllowsArbitraryLoads`, no ATS exceptions. Ephemeral sessions have no URL cache. The proxy password comes from the Keychain.
- **Keychain.** Data-protection Keychain, `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly` (never synced), shared through the team-prefixed access group. Per-vault accounts are suffixed with the vault ID; imports never reuse the legacy names. Secrets are dropped from memory on lock.
- **Lock gate.** The extension refuses every call while the app's lock file is missing, unreadable, locked or has an empty token. It drops the cached session when the token changes, re-checks after unlocking, refuses orphan domains, and refuses a vault whose `jti` doesn't match the domain. This now has tests (`FileProviderExtensionTests`, #149).
- **Entitlements.**
  - Extension: sandbox, network client, app group and keychain group only.
  - App: as M6, plus user-selected read-write files.
  - No `get-task-allow` in release, no `allow-dyld-environment-variables`, no `allow-unsigned-executable-memory`.
- **Hardened runtime and notarization.** `ENABLE_HARDENED_RUNTIME: YES` on both targets. `make-release.sh` signs with Developer ID and `--timestamp`, runs `codesign --verify --deep --strict`, notarizes app and DMG with `notarytool` (API key from the gitignored `release/notary.env`, never printed), staples both, and fails the release if macFUSE is hard-linked (`check-macfuse-weak-link.sh`).
- **Cryptomator CVEs from 2026.** These don't apply:
  - CVE-2026-32303, 32309, 33472, 32317 and 32318 cover Hub key loading; CryptoMako has no Hub support.
  - CVE-2026-32310 (unverified `kid` used as a path) doesn't apply because CryptoMako never resolves `kid`.
  - CVE-2026-29110 (cleartext paths in logs): CryptoMako logs names with `.private(mask: .hash)`; see L5.

## Re-running

```bash
make security                                  # the CI gate (HIGH+)
trivy fs --scanners vuln,secret,misconfig --skip-dirs .build --skip-dirs release/dist .
syft dir:. --exclude './.build/**' -o cyclonedx-json=sbom.json && grype sbom:sbom.json
osv-scanner scan --lockfile Package.resolved
(cd linux && govulncheck ./...)
gitleaks git . --redact
```
