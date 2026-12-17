# M3 — Writes (remote-only)

CryptoMako writes exist to put Cryptomator ciphertext on **remote** object storage
(S3/MinIO). There is no local vault copy as the destination of truth.

## Success criterion

`createItem` / `modifyItem` / `deleteItem` report success to File Provider **only
after** `ObjectStore.putObject` / `deleteObject` completes on the remote store.
A 2xx PUT response is the commit; there is no follow-up HEAD (it doubled the
round trips per object). Transport drops are retried up to 5 times; HTTP errors
are not retried.

If the remote put fails, the provider returns an error. Finder must not be told
the file is saved in the vault. Returning success without a remote put previously
allowed rclone to fill `~/Library/CloudStorage/CryptoMako-CryptoMako` with tens of
gigabytes of local-only data while MinIO still held only the fixture vault.

Local `DirectoryObjectStore` is for CLI `--local`, unit tests, and explicit Local
mode in the app window — not for File Provider mounts. The extension refuses
Local storage mode.

## Semantics

- Create folder: new UUID dirId, `Put` `dir.c9r` (plaintext ID) in the parent, `Put`
  `dirid.c9r` under `d/XX/YYY/`: the ID encrypted like file content (header + one
  chunk, 132 bytes), as Cryptomator writes it (1.2.8; earlier builds wrote the plain
  ID). Readers accept encrypted, plaintext and empty `dirid.c9r`; listings ignore it.
- Create/overwrite file: `encryptContent` to a temp file with a **new** header and
  nonces, then `Put` `.c9r` (or shortened `.c9s` / `name.c9s` + `contents.c9r`).
- Delete file: `Delete` ciphertext object(s).
- Delete folder: delete `dir.c9r` + `dirid.c9r` (Finder: recursive). Every spelling
  of the name (padded/unpadded) goes.
- Long names: `.c9s` folder names are written padded (27 characters + "="), like stock
  Cryptomator; unpadded ones from older builds are still read, and are overwritten in
  place.
- Rename/move (1.2.8): files copy their ciphertext to the new encrypted name and parent
  (server-side copy), then delete the old object; folders move only `dir.c9r` (+
  `name.c9s`), contents stay put. A rename rewrites an unpadded `.c9s` name padded.
  Finder keeps the item's identifier through an alias map.
- Conflicts (1.2.8): uploads are conditional on the ETag that was read (`If-Match`;
  `If-None-Match: *` for new files). On a 412 the server copy stays and ours is saved
  as `name (Conflict from <device> YYYY-MM-DD HHmm).ext` (local time). Providers that
  reject conditional headers get a HEAD ETag check right before the upload.
- Trash (1.2.8): Finder's Delete asks for confirmation before deleting from the bucket.
  A reparent to the system trash moves the item to a `CryptoMako Trash` folder in the
  vault instead; deleting from there is permanent.

## Interop gate (follow-up)

1. Create/edit/delete in Finder on an S3 vault.
2. `cryptomako ls --path / --recursive` shows the same names.
3. Download the prefix; unlock in stock Cryptomator; Directory Health Check clean.
4. Reverse: create in Cryptomator, refresh in CryptoMako.

## Bucket-scoped credentials

Never call `CreateBucket` or `HeadBucket`. Assume the bucket exists.
