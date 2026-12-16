# Interop fixtures

Frozen test data shared by the Go (linux/) and Swift test suites. Nothing here is a
real secret: the vault passwords are public test strings and the access keys are
placeholders.

| Path | Made by | How |
|---|---|---|
| `linux/vault` + `linux/PASSWORD.txt` | Linux CLI (Go) | `vault.CreateGoldenFixture` with the password in PASSWORD.txt |
| `macos/vault` + `macos/PASSWORD.txt` | macOS (Swift) | `swift run cryptomako fixture --output fixtures/interop/macos/vault --password-file fixtures/interop/macos/PASSWORD.txt` |
| `ios-vault/vault` + `ios-vault/PASSWORD.txt` | iOS (Swift, CryptoMakoVault) | Copied from github.com/guillebot/cryptomako-ios `fixtures/interop/ios` (commit 157fbf8, regenerated with Cryptomator-style dirid.c9r) with `gh api`; see `ios-vault/README.md` |
| `cryptomator/vault` + `cryptomator/PASSWORD.txt` | stock Cryptomator (cryptofs 2.13.0 / cryptolib 2.4.0) | `cryptomator/Make.java` (see its README): padded .c9s names, encrypted dirid.c9r (root 96 bytes, subfolders 132) |
| `unpadded-names/vault` | derived | `linux/vault` with every padded encrypted name renamed to its unpadded spelling, as Windows wrote names before 1.2.7 |
| `vaults-json/linux.json` | Linux CLI | `cryptomako vaults add` + `vaults set` output |
| `vaults-json/macos.json` | macOS shape | `JSONEncoder.vaultProfiles` (sorted keys, ISO 8601, `finderName` from 1.2.6) |
| `vaults-json/windows.json` | Windows shape | Synthesized from `windows/src/CryptoMako.Vault/VaultProfiles.cs` (System.Text.Json: fractional-second `DateTimeOffset`, extra `pathStyle`) |
| `vaults-json/minimal.json` | hand-written | Only the required-looking keys; every other key missing |

All vaults except `cryptomator/` hold the golden tree (`fixtures/expected-ls.txt`): hello.txt,
café résumé.txt, a 184-character name (shortened to .c9s), notes/todo.md and
bin/tiny.png.

`windows/vault` + `windows/PASSWORD.txt` was made by the fixed Windows library
(padded base64url names, scrypt cost 2). Follow-up: add an iOS
vaults.json sample from their own agents.
