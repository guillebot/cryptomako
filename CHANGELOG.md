# Changelog

## 1.2.12

### macOS
- Finder names: the Finder location uses the vault name, or the custom
  "Name in Finder", without a "CryptoMako - " prefix. macOS adds the app name
  in front, so the sidebar shows "CryptoMako - <name>" once instead of twice.
  A stored or imported leading "CryptoMako - " is stripped. The location is
  never named a bare "CryptoMako". Existing locations are renamed in place on
  the next unlock or mount, and domain identifiers stay the same. (#131)
- Imported vaults use their vault name in Finder. (#131)
- Hide from Spotlight: a per-vault setting, off by default. While it is on, the
  Finder location is registered with a `.noindex` suffix, which Spotlight skips.
  (#126)

### Windows
- List root / List recursive, and a UI that stays responsive during backup. (#108)
- The UI stays responsive during backup, with a UI stall watchdog. (#124)
- Not in 1.2.12, planned for 1.2.13: Windows share vault and import (#129),
  Explorer names (#130), backup skip parity (#127) and the large-file backup
  timeout fix (#134).

## 1.2.11

### macOS
- **Export Vault…**: saves a vault's connection settings, S3 secret key and
  vault password to an encrypted `.cryptomako-vault` file, protected by an
  export passphrase, after Touch ID or the login password. (#128)
- **Import Vault…**: adds a vault from an encrypted export file or a pasted
  `cryptomako-vault:1:` share string. The imported vault is always new and
  separate. (#128)
- **Share Vault…**: after Touch ID or the login password, shows the vault
  details, the share string and a QR code. Secrets stay masked until Reveal.
  Copied values are cleared from the clipboard after 60 seconds. (#128)
- Share format: [docs/vault-share-format.md](docs/vault-share-format.md).
