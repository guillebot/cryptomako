# CryptoMako for Android

Active development in [guillebot/cryptomako-android](https://github.com/guillebot/cryptomako-android).
Not published on Play.

## Share vault

Vault sharing (QR code and paste import) is merged on Android `main`
([PR #8](https://github.com/guillebot/cryptomako-android/pull/8)).

**Share vault** asks for biometrics or the device credentials first. It then
shows the vault details (name, endpoint, region, bucket, prefix, path style,
access key ID, secret key and vault password), the full share string starting
with `cryptomako-vault:1:`, and a QR code. Copied values are cleared from the
clipboard after about 60 seconds. Only S3 vaults can be shared this way.

## Import a vault

Add a vault by scanning a vault QR code or by pasting a
`cryptomako-vault:1:` string. The import creates a new vault, and adds a number
to the name if it is already used.

## Encrypted export file

Android does not read or write the encrypted `.cryptomako-vault` file.

Format details: [docs/vault-share-format.md](../vault-share-format.md). Test
vectors: [fixtures/vault-share/v1.json](../../fixtures/vault-share/v1.json).
