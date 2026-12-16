# iOS interop fixture

Made by the iOS code path (CryptoMakoVault: VaultCreator.create + VaultSession
createDirectory / createOrOverwriteFile over DirectoryObjectStore), holding the golden
tree from fixtures/expected-ls.txt: hello.txt, café résumé.txt, a 184-character name
(shortened to .c9s), notes/todo.md and bin/tiny.png.

PASSWORD.txt is a public test string, not a secret.

Regenerate (refuses to overwrite; delete ios/vault first):

    CRYPTOMAKO_WRITE_IOS_FIXTURE=1 swift test --filter InteropFixtureTests/testWriteIOSFixture

linux/, macos/ and vaults-json/ are copies of github.com/guillebot/cryptomako
fixtures/interop (main, PR #111). Tests/CryptoMakoVaultTests/InteropFixtureTests.swift
unlocks all three vaults, checks names and contents, and decodes every vaults.json sample.

dirid.c9r follows the Cryptomator spec since build 107 (regenerated then): every
folder's dirid.c9r is its directory ID encrypted like file content, and the root's is an
encrypted empty file. dir.c9r still holds the plaintext ID. Readers ignore dirid.c9r
when listing; it exists for recovery only.
