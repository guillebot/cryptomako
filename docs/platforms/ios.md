# CryptoMako for iOS

Current build: iOS 1.0 (112). The source is released at
[guillebot/cryptomako-ios v1.0-build112](https://github.com/guillebot/cryptomako-ios/releases/tag/v1.0-build112).

iOS ships through TestFlight only, so no iOS binary is published on GitHub.
Build 112 is in External Testers but has not been submitted for beta review.
Build 107 is waiting for beta review. 1.0 has not been submitted to the App
Store.

The iOS docs were updated in cryptomako-ios PR #16.

## Features

- Multiple vaults. Each vault is shown in the Files app as
  **CryptoMako - <vault>**.
- Trash.
- Leave no traces when locked.
- Automatic remote refresh.
- **Share Vault…**, behind Face ID or the passcode. It shows the vault details,
  the share string and the QR code.
- **Add Vault** with **Scan Vault QR** and paste of a
  `cryptomako-vault:1:` string.

## Limits

- HTTPS endpoints only, and always path-style addresses.
- The same vault can't be added twice on one phone.
- No encrypted `.cryptomako-vault` export or import file.
- No Hide from Spotlight, because iOS has no switch for it. The only related
  controls are Leave no traces and Settings > Siri & Search > Files >
  "Show Content in Search".

iOS Files content can be indexed by Spotlight.

Format details: [docs/vault-share-format.md](../vault-share-format.md). Test
vectors: [fixtures/vault-share/v1.json](../../fixtures/vault-share/v1.json).
