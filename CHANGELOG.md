# Changelog

## 1.2.13

### macOS
- Finder: when macOS asks to create a folder that already exists in the vault,
  the pending item is linked to the existing remote folder instead of failing
  with "already exists". Before, such folders stayed pending uploads and their
  contents never appeared in Finder. A file with the same name is linked only
  when its content is identical; otherwise the conflict copy is kept. Remote
  content is never overwritten. (#138)
- The working set no longer asks macOS to re-import the vault while the vault
  is locked or an unlock failed. (#138)

### Windows
- Backup skips files that are already in the vault, saves the index during a
  run, and shows a saved-password hint. (#127)
- Share vault and Import vault using the `cryptomako-vault:1` format. (#129)
- Explorer vault names match macOS 1.2.12: the "Name in Finder" is used, the
  prefix is never doubled, and a hint is shown in settings and Add Vault. (#130)
- Large backup uploads no longer stop at a fixed 120 s limit; an upload is
  cancelled only when it makes no progress for 120 s. (#134)
- Explorer: opening a subfolder no longer fails with error 1921, and a provider
  handle leak is fixed. (#136)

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
