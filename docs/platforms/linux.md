# CryptoMako for Linux

The Go CLI and FUSE mount live in [`linux/`](../../linux/). Install the `.deb` from
[Releases](https://github.com/guillebot/cryptomako/releases). See
[linux/README.md](../../linux/README.md) for the commands.

## Share Vault and Import Vault

Not available on Linux `main` yet. `cryptomako vault share <name>` (print the
fields and a terminal QR code) and `cryptomako vault import <payload>` are planned
as a follow-up.

The encrypted `.cryptomako-vault` export file is a macOS feature in 1.2.11 and
later. Linux does not read or write it yet.

The share string format is described in
[docs/vault-share-format.md](../vault-share-format.md), with test vectors in
[fixtures/vault-share/v1.json](../../fixtures/vault-share/v1.json).
