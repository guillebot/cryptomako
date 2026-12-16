import org.cryptomator.cryptofs.*;
import org.cryptomator.cryptolib.api.*;
import org.cryptomator.cryptolib.common.MasterkeyFileAccess;
import java.net.URI;
import java.nio.file.*;
import java.security.SecureRandom;

public class Make {
  public static void main(String[] a) throws Exception {
    Path vault = Paths.get(a[0]);
    String pass = a[1];
    Files.createDirectories(vault);
    SecureRandom rnd = SecureRandom.getInstanceStrong();
    MasterkeyFileAccess mfa = new MasterkeyFileAccess(new byte[0], rnd);
    try (Masterkey mk = Masterkey.generate(rnd)) {
      mfa.persist(mk, vault.resolve("masterkey.cryptomator"), pass);
    }
    MasterkeyLoader loader = uri -> mfa.load(vault.resolve("masterkey.cryptomator"), pass);
    CryptoFileSystemProperties props = CryptoFileSystemProperties.cryptoFileSystemProperties().withKeyLoader(loader).build();
    CryptoFileSystemProvider.initialize(vault, props, URI.create("masterkeyfile:masterkey.cryptomator"));
    try (FileSystem fs = CryptoFileSystemProvider.newFileSystem(vault, props)) {
      Files.writeString(fs.getPath("/hello.txt"), "hello cryptomako\n");
      Files.writeString(fs.getPath("/caf\u00e9 r\u00e9sum\u00e9.txt"), "accents\n");
      Files.createDirectory(fs.getPath("/notes"));
      Files.writeString(fs.getPath("/notes/todo.md"), "buy milk\nwalk the dog\n");
      Files.createDirectory(fs.getPath("/notes/deeper"));
      Files.writeString(fs.getPath("/" + "long-name-".repeat(18) + "end.txt"), "long\n");
      Files.createDirectory(fs.getPath("/" + "long-dir-".repeat(20) + "end"));
      Files.createFile(fs.getPath("/empty.txt"));
    }
  }
}
