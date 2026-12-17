# Logging (all platforms)

This is the shared contract for turning CryptoMako's logging on or off and choosing how much it writes. Each platform implements it in its own UI and log backend. macOS implements it in the release after 1.2.13; the other platforms follow this page.

## Setting

| | |
|---|---|
| Prefs key | `logLevel` |
| Values | `off`, `error`, `warning`, `info`, `debug` |
| Default | `warning` (also used for a missing key, an unknown value or a wrong type) |
| Lenient read | Case-insensitive; `warn` reads as `warning` |
| Rule | `off` writes nothing. Otherwise a message is written when its level is the chosen level or more severe (`error` > `warning` > `info` > `debug`). |

Map the backend's own levels onto these five: notice → `info`, trace or verbose → `debug`, fault, critical or fatal → `error`.

## Where it is stored

The key lives in the app-wide preferences file that every process of the platform reads. That file holds no secrets.

| Platform | File |
|---|---|
| macOS | App group: `~/Library/Group Containers/H4K6YW7MQM.group.net.gschimmel.cryptomako/app-preferences.json` (app, File Provider extension, Sync volume, CLI) |
| Windows | `%AppData%/CryptoMako/app-preferences.json` |
| Linux | `$XDG_CONFIG_HOME/cryptomako/app-preferences.json` (default `~/.config/cryptomako/`, next to `config.json`) |
| iOS, Android | The app's shared preferences, with the same key and values. iOS stores them in the app group so the File Provider extension sees them. |

## Live pickup

A change must reach running processes without a restart. On macOS the app saves the file and every process re-reads the level at most every 2 seconds, checking the file's modification date and decoding it only when that changed. The File Provider extension and the FUSE volume therefore follow a change within about 2 seconds. Other platforms can use a file watcher or the same polling. Logging must never fail an operation: if the file can't be read, use `warning`.

## UI

Put a **Logging** section in Settings with:

- A **Write diagnostic logs** on/off switch. Off sets `off`. On sets `warning`.
- A **Level** picker with Errors, Warnings, Info and Debug, disabled while logging is off.
- Optional: a way to get the logs out, such as **Export Logs…** or opening the system log viewer.

## What may be logged

This applies at every level, Debug included:

- Never log cleartext file or folder names, cleartext paths, vault passwords or passphrases, masterkeys or derived keys, the vault JWT (`vault.cryptomator`), S3 secret keys, presigned URLs, share strings (`cryptomako-vault:1:…`) or export-file contents.
- Ciphertext object keys, dirId hashes, counts, sizes, timings, HTTP status codes and error domains or codes are fine.
- Error text from the OS or a library can contain names and paths. Redact it before logging it as public text. macOS does this with `LogRedaction.describe(error)`, which keeps the type, domain and code and replaces quoted names, paths, URLs (only scheme and host are kept), JWTs, AWS key IDs and long tokens.
- Wrong password and corrupt vault both appear as unlock failed (see [50-security.md](50-security.md)).

## macOS implementation

- `CryptoMakoLogging` (SwiftPM target; CryptoMakoShared re-exports it) contains `LogLevel`, `LogLevelGate`, `CMLog`, `LogRedaction` and `LogExport`.
- `CMLog(category:)` wraps `os.Logger` (subsystem `net.gschimmel.cryptomako`). Each level property returns the logger only when that level is on, so call sites keep `os.Logger`'s privacy annotations and skip building messages for disabled levels:
  ```swift
  log.debug?.debug("listed \(count, privacy: .public) items in \(dirId, privacy: .private(mask: .hash))")
  log.error?.error("unlock failed: \(LogRedaction.describe(error), privacy: .public)")
  ```
- Entries go to the macOS unified log, which bounds and rotates its own storage. **Settings → Logging → Export Logs…** saves the last 24 hours (`log show --info --debug --predicate 'subsystem == "net.gschimmel.cryptomako"'`) to a file with mode 0600. Private values stay redacted in the export. CryptoMako does not write a separate log file.
- Tests: `Tests/CryptoMakoVaultTests/LoggingTests.swift`.
