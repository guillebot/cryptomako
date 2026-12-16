# Stock Cryptomator vault

Made by stock Cryptomator code: cryptofs 2.13.0 with cryptolib 2.4.0 from Maven Central
(Java 25), through `CryptoFileSystemProvider.initialize` / `newFileSystem`. It is the
reference for what Cryptomator writes:

- root `dirid.c9r` is 96 bytes: a 68-byte header plus one empty content chunk (28 bytes);
- each subfolder's `dirid.c9r` is 132 bytes: header plus one chunk holding the 36-character folder ID;
- `dir.c9r` holds the folder ID in plain text (36 bytes);
- long names use a padded .c9s folder name (27 characters + "=");
- an empty file is a 68-byte header only.

Contents: hello.txt, café résumé.txt, notes/todo.md, notes/deeper/, a 187-character file
name and a 189-character folder name (both shortened), and empty.txt.
PASSWORD.txt is a public test string, not a secret.

The harness (Make.java) is in this folder; regenerate with
`javac -cp 'lib/*' Make.java && java -cp 'lib/*:.' Make <dir> "$(cat PASSWORD.txt)"`
after `mvn dependency:copy-dependencies` for org.cryptomator:cryptofs:2.13.0.
