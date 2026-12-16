# Feature matrix

Status for v1.2.12. "Coming" means the feature is in an open PR that is not
merged on that platform's `main` yet. Only features merged on each platform's
`main` are marked yes.

| Feature | macOS 1.2.12 | Linux | Windows (main) | iOS 1.0 (112) | Android (main, active) |
|---|---|---|---|---|---|
| Share vault (text + QR) | yes | no (planned) | coming (1.2.13, #129) | yes | yes |
| Scan QR / paste share string | paste only | no (planned) | coming (1.2.13, #129) | yes | yes |
| Encrypted .cryptomako-vault export/import | yes | no | no | no | no |
| Hide from Spotlight | yes (.noindex) | n/a | n/a | no | no |
| Trash | yes | no | no | yes | yes |
| Leave no traces when locked | yes | no | no | yes | yes |

Platform notes: [macOS](docs/platforms/macos.md), [Linux](docs/platforms/linux.md),
[Windows](docs/platforms/windows.md), [iOS](docs/platforms/ios.md),
[Android](docs/platforms/android.md).

Share format: [docs/vault-share-format.md](docs/vault-share-format.md), test
vectors [fixtures/vault-share/v1.json](fixtures/vault-share/v1.json).
