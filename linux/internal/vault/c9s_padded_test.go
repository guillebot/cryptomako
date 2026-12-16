package vault

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// Stock Cryptomator writes .c9s folder names padded (base64url of SHA-1 = 27 chars + "=").
// CryptoMako wrote them unpadded before 1.2.8 and padded since. The spelling the
// writer did not choose must stay readable, writable (in place) and deletable.
func TestPaddedC9sFolderIsUsable(t *testing.T) {
	root, unlock := unpaddedVault(t)
	s0 := unlock()
	var long node
	for _, f := range GoldenFixtureFiles {
		if len(f.Path) > 150 {
			long = nodeNamed(t, s0, f.Path)
		}
	}
	folder := strings.TrimSuffix(long.ciphertextKey, "contents.c9r")
	bare := strings.TrimSuffix(strings.TrimSuffix(folder, "/"), ".c9s")
	i := strings.LastIndex(bare, "/")
	hash := bare[i+1:]
	if !strings.HasSuffix(hash, "=") {
		t.Fatalf("1.2.8 writes padded .c9s names, got %s", hash)
	}
	// Move it to the unpadded spelling older CryptoMako wrote.
	padded := bare[:i+1] + strings.TrimRight(hash, "=") + ".c9s/"
	if err := os.Rename(filepath.Join(root, folder), filepath.Join(root, padded)); err != nil {
		t.Fatal(err)
	}
	s := unlock()
	p := "/" + long.clearName
	if n := nodeNamed(t, s, p); n.ciphertextKey != padded+"contents.c9r" {
		t.Fatalf("key %s", n.ciphertextKey)
	}
	if got := readAll(t, s, p); got == "" {
		t.Fatal("empty")
	}
	if _, err := s.List("/", false); err != nil {
		t.Fatal(err)
	}
	if err := s.PutFile(p, []byte("v2")); err != nil {
		t.Fatal(err)
	}
	if got := readAll(t, s, p); got != "v2" {
		t.Fatalf("after overwrite %q", got)
	}
	if exists(root, folder+"contents.c9r") {
		t.Fatal("overwrite created a second .c9s folder instead of using the stored one")
	}
	entries, _ := s.List("/", false)
	n := 0
	for _, e := range entries {
		if e.Name == p {
			n++
		}
	}
	if n != 1 {
		t.Fatalf("listed %d times", n)
	}
	if err := s.DeleteFile(p); err != nil {
		t.Fatal(err)
	}
	if exists(root, padded+"contents.c9r") {
		t.Fatal("stored .c9s not deleted")
	}
}
