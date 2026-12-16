# CryptoMako for Windows

The .NET 8 CLI, the Avalonia desktop app and the Explorer (CfAPI) mount live in
[`windows/`](../../windows/). Install by unzipping the win-x64 desktop or CLI zip
from [Releases](https://github.com/guillebot/cryptomako/releases).

## Share Vault and Import Vault

**Coming.** Share vault and import from a `cryptomako-vault:1:` string are in
Windows PR #129, which is not merged on `main`. It is planned for 1.2.13, not 1.2.12.

## Explorer names

Every vault, vault #1 (the migrated single vault) included, shows `CryptoMako - <vault>`
in Windows Explorer, matching the macOS 1.2.12 Finder naming (#130, with vault #1 in this follow-up). The name part is `finderName` when set, otherwise the vault name.
Sync root ids are unchanged, so existing Explorer entries are renamed on the next connect.

The share string format is described in
[docs/vault-share-format.md](../vault-share-format.md), with test vectors in
[fixtures/vault-share/v1.json](../../fixtures/vault-share/v1.json).
