# CryptoMako share string format (version 1)

"Share Vault…" (macOS 1.2.11) shows a vault's connection and saved passwords as
fields, as one **share string**, and as a QR code of that string. "Import Vault…"
accepts a pasted share string. Other platforms can read and write the same string.

## Security

The share string is **not encrypted**. Anyone who sees the string or scans the QR
code gets the vault password and the S3 secret key. Share it only over a trusted
channel, and don't store screenshots of it. For a file that is safe to store or
send, use **Export Vault…**, which writes an encrypted .cryptomako-vault file
(see below).

## Share string

    cryptomako-vault:1:<payload>

- The prefix is the literal ASCII text "cryptomako-vault:1:". The "1" is the format version.
- <payload> is the **base64url** encoding of the UTF-8 JSON below, using the
  alphabet A-Z a-z 0-9 - _ ("-" and "_" instead of "+" and "/"), **without "=" padding**.
- Readers ignore surrounding whitespace (for example a trailing newline).
- Readers should also accept "=" padding, so padded encoders still interoperate.
- A string that starts with "cryptomako-vault:" but a different version is
  rejected as unsupported.

## JSON

UTF-8, a single object:

| Key | Type | Required | Default when missing |
|---|---|---|---|
| v | integer | no | 1 (a different value is rejected) |
| name | string | yes | – |
| endpoint | string, https://… | yes | – |
| region | string | no | "us-east-1" |
| bucket | string | yes | – |
| prefix | string | no | "" |
| pathStyle | boolean | no | true |
| accessKeyId | string | no | "" |
| secretAccessKey | string | no | "" |
| vaultPassword | string | no | "" |

- "endpoint" must be an `https://` URL with a host and without a user name or
  password. Every CryptoMako client refuses other endpoints when it connects,
  and readers should reject them at import.
- **Unknown keys are ignored** on read.
- Key order is not significant. Writers may sort keys.
- "pathStyle": false (virtual-hosted-style URLs) is carried in the string. The
  macOS app uses path-style S3 and keeps a false value as the "pathStyle" key in
  vaults.json, which Windows and Linux read.

Example JSON (dummy values):

    {"accessKeyId":"TESTACCESSKEY0000000","bucket":"test-bucket","endpoint":"https://s3.example.invalid:9000","name":"Test Vault","pathStyle":true,"prefix":"photos/","region":"us-east-1","secretAccessKey":"TEST-SECRET-NOT-REAL","v":1,"vaultPassword":"dummy-vault-password"}

Its share string:

    cryptomako-vault:1:eyJhY2Nlc3NLZXlJZCI6IlRFU1RBQ0NFU1NLRVkwMDAwMDAwIiwiYnVja2V0IjoidGVzdC1idWNrZXQiLCJlbmRwb2ludCI6Imh0dHBzOi8vczMuZXhhbXBsZS5pbnZhbGlkOjkwMDAiLCJuYW1lIjoiVGVzdCBWYXVsdCIsInBhdGhTdHlsZSI6dHJ1ZSwicHJlZml4IjoicGhvdG9zLyIsInJlZ2lvbiI6InVzLWVhc3QtMSIsInNlY3JldEFjY2Vzc0tleSI6IlRFU1QtU0VDUkVULU5PVC1SRUFMIiwidiI6MSwidmF1bHRQYXNzd29yZCI6ImR1bW15LXZhdWx0LXBhc3N3b3JkIn0

## Import rules

- Import always creates a **new** vault with a new id, stored in per-vault
  Keychain items ("s3-secret-key.<id>" and "vault-password.<id>"), never in the
  legacy names ("s3-secret-key", "vault-password") that a migrated single-vault
  install uses.
- If the name is already used, a number is added ("Name 2", "Name 3", …). The
  Finder name is made unique the same way.
- A wrong export passphrase or a damaged file or string imports nothing.

## Test vectors

fixtures/vault-share/v1.json has three vectors: a full payload, an unpadded edge
case with missing optional fields (defaults), and one with unknown keys. Each has
the exact payload string, the decoded JSON and the expected fields. All values
are dummies.

## Encrypted export file (.cryptomako-vault)

Written by **Export Vault…**. UTF-8 JSON with no plaintext secrets:

    {
      "format": "cryptomako-vault",
      "version": 1,
      "kdf": {"algorithm": "pbkdf2-hmac-sha256", "iterations": 600000, "salt": "<base64, 16 bytes>"},
      "cipher": "aes-256-gcm",
      "sealed": "<base64 of nonce (12 bytes) | ciphertext | tag (16 bytes)>"
    }

- Key: PBKDF2-HMAC-SHA256 of the export passphrase (NFKC-normalized), 600,000
  iterations, 32 bytes.
- AES-256-GCM with a random 12-byte nonce. The additional authenticated data is
  the canonical JSON of {"cipher":…,"format":…,"kdf":{…},"version":…} (keys
  sorted), so changing the header makes decryption fail.
- The plaintext is JSON: name, finderName (optional), settings (the vaults.json
  settings object: storageMode, endpoint, region, bucket, prefix, accessKey,
  localVaultPath, autoReconnect, plus unknown keys), removeFromMacWhenLocked,
  s3SecretKey, vaultPassword, exportedAt, exportedBy. The profile id and File
  Provider domain are not included.

## Platform notes

- iOS: Share Vault… and import by Scan Vault QR or paste are supported. iOS accepts HTTPS endpoints only and always uses path-style addresses, can't add the same vault twice on one phone, and has no encrypted .cryptomako-vault export or import file.
