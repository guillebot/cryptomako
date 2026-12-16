package vault

import (
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/guillebot/cryptomako/linux/internal/config"
)

// fixtures/interop/cryptomator was made by stock Cryptomator (cryptofs 2.13.0 /
// cryptolib 2.4.0, see its README). It must open here, and its dirid.c9r files
// are encrypted: header + one chunk (root: empty ID, 96 bytes; subfolders 132 bytes).
func stockVault(t *testing.T) (string, *Session) {
	t.Helper()
	dir := filepath.Join("..", "..", "..", "fixtures", "interop", "cryptomator")
	pass, err := os.ReadFile(filepath.Join(dir, "PASSWORD.txt"))
	if err != nil {
		t.Fatalf("missing fixture: %v", err)
	}
	root, _ := filepath.Abs(filepath.Join(dir, "vault"))
	s, err := Unlock(config.Config{LocalRoot: root, Passphrase: strings.TrimSpace(string(pass))})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { s.Close() })
	return root, s
}

var stockFiles = map[string]string{
	"/hello.txt":                      "hello cryptomako\n",
	"/caf\u00e9 r\u00e9sum\u00e9.txt": "accents\n",
	"/notes/todo.md":                  "buy milk\nwalk the dog\n",
	"/" + strings.Repeat("long-name-", 18) + "end.txt": "long\n",
	"/empty.txt": "",
}

func TestStockCryptomatorVaultOpens(t *testing.T) {
	_, s := stockVault(t)
	for p, want := range stockFiles {
		if got := readAll(t, s, p); got != want {
			t.Fatalf("%s: %q", p, got)
		}
	}
	for _, d := range []string{"/notes/deeper", "/" + strings.Repeat("long-dir-", 20) + "end"} {
		if n, err := s.resolve(d); err != nil || n.dirID == "" {
			t.Fatalf("dir %s: %v", d, err)
		}
	}
}
