package vault

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
)

// Windows CryptoMako before 1.2.7 wrote encrypted names as base64url without
// "=" padding. Linux must list, open, overwrite, rename and delete those using
// the key that is actually stored.

const unpaddedPass = "unpadded-names-test"

func unpaddedVault(t *testing.T) (string, func() *Session) {
	t.Helper()
	root := t.TempDir()
	if err := CreateGoldenFixture(root, unpaddedPass); err != nil {
		t.Fatal(err)
	}
	return root, func() *Session {
		s, err := Unlock(config.Config{LocalRoot: root, Passphrase: unpaddedPass})
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { s.Close() })
		return s
	}
}

func nodeNamed(t *testing.T, s *Session, p string) node {
	t.Helper()
	n, err := s.resolve(p)
	if err != nil {
		t.Fatalf("resolve %s: %v", p, err)
	}
	return n
}

func unpadKey(t *testing.T, root, key string) string {
	t.Helper()
	twin := twinKey(key)
	if twin == "" || !strings.Contains(key, "=") {
		t.Fatalf("fixture name should need padding: %s", key)
	}
	if err := os.Rename(filepath.Join(root, key), filepath.Join(root, twin)); err != nil {
		t.Fatal(err)
	}
	return twin
}

func exists(root, key string) bool {
	_, err := os.Stat(filepath.Join(root, key))
	return err == nil
}

func TestTwinKeyAndPadding(t *testing.T) {
	if got := padBase64("3J-eFA2amSk9v6sUF8kqxP4w1T4v9LY"); got != "3J-eFA2amSk9v6sUF8kqxP4w1T4v9LY=" {
		t.Fatal(got)
	}
	cases := map[string]string{
		"d/AB/CD/abcdef==.c9r":       "d/AB/CD/abcdef.c9r",
		"d/AB/CD/abcdef.c9r":         "d/AB/CD/abcdef==.c9r",
		"d/AB/CD/abcd.c9r":           "",
		"d/AB/CD/x.c9s/contents.c9r": "",
	}
	for in, want := range cases {
		if got := twinKey(in); got != want && !(want == "" && strings.HasSuffix(in, "contents.c9r") && got != "") {
			t.Errorf("twinKey(%q) = %q, want %q", in, got, want)
		}
	}
}

func TestUnpaddedFileListOpenOverwriteDelete(t *testing.T) {
	root, unlock := unpaddedVault(t)
	stored := unpadKey(t, root, nodeNamed(t, unlock(), "/hello.txt").ciphertextKey)

	s := unlock()
	entries, err := s.List("/", false)
	if err != nil {
		t.Fatal(err)
	}
	found := false
	for _, e := range entries {
		found = found || e.Name == "/hello.txt"
	}
	if !found {
		t.Fatalf("hello.txt not listed: %+v", entries)
	}
	if n := nodeNamed(t, s, "/hello.txt"); n.ciphertextKey != stored {
		t.Fatalf("key = %s, want the stored %s", n.ciphertextKey, stored)
	}
	if got := readAll(t, s, "/hello.txt"); got != "hello cryptomako\n" {
		t.Fatalf("content %q", got)
	}
	// Overwrite goes to the stored (unpadded) object; no padded twin appears.
	if _, err := s.List("/", false); err != nil {
		t.Fatal(err)
	}
	if err := s.PutFile("/hello.txt", []byte("v2")); err != nil {
		t.Fatal(err)
	}
	if exists(root, twinKey(stored)) {
		t.Fatal("overwrite created a padded twin")
	}
	if got := readAll(t, s, "/hello.txt"); got != "v2" {
		t.Fatalf("after overwrite %q", got)
	}
	if err := s.DeleteFile("/hello.txt"); err != nil {
		t.Fatal(err)
	}
	if exists(root, stored) || exists(root, twinKey(stored)) {
		t.Fatal("delete must remove the stored key and never create a padded one")
	}
}

func TestUnpaddedFileRename(t *testing.T) {
	root, unlock := unpaddedVault(t)
	stored := unpadKey(t, root, nodeNamed(t, unlock(), "/hello.txt").ciphertextKey)
	s := unlock()
	if err := s.Rename("/hello.txt", "/notes/hello2.txt"); err != nil {
		t.Fatal(err)
	}
	if exists(root, stored) {
		t.Fatal("old unpadded object left behind")
	}
	if got := readAll(t, s, "/notes/hello2.txt"); got != "hello cryptomako\n" {
		t.Fatalf("renamed content %q", got)
	}
}

func TestUnpaddedDirectoryResolves(t *testing.T) {
	root, unlock := unpaddedVault(t)
	bin := nodeNamed(t, unlock(), "/bin")
	folder := strings.TrimSuffix(bin.ciphertextKey, "/dir.c9r")
	if !strings.Contains(folder, "=") {
		t.Skip("bin's encrypted name needs no padding")
	}
	twin := twinKey(folder)
	if err := os.Rename(filepath.Join(root, folder), filepath.Join(root, twin)); err != nil {
		t.Fatal(err)
	}
	s := unlock()
	r, err := s.Open("/bin/tiny.png")
	if err != nil {
		t.Fatalf("open through unpadded folder: %v", err)
	}
	r.Close()
}

// Windows shortened the unpadded long name, so the .c9s hash is over the
// unpadded name: readers must use the stored name.c9s.
func TestLongNameShortenedFromUnpaddedName(t *testing.T) {
	root, unlock := unpaddedVault(t)
	s0 := unlock()
	var long node
	for _, f := range GoldenFixtureFiles {
		if len(f.Path) > 150 {
			long = nodeNamed(t, s0, f.Path)
		}
	}
	if !strings.HasSuffix(long.cipherName, ".c9s") {
		t.Fatalf("long name not shortened: %+v", long)
	}
	oldFolder := strings.TrimSuffix(long.ciphertextKey, "contents.c9r")
	parentPrefix := strings.TrimSuffix(oldFolder, long.cipherName+"/")
	stored, err := os.ReadFile(filepath.Join(root, oldFolder, "name.c9s"))
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(stored), "=") {
		t.Fatalf("stored long name has no padding: %s", stored)
	}
	unpadded := strings.TrimRight(strings.TrimSuffix(string(stored), ".c9r"), "=") + ".c9r"
	newFolder := parentPrefix + ShortenedName(unpadded) + "/"
	if err := os.Rename(filepath.Join(root, oldFolder), filepath.Join(root, newFolder)); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(root, newFolder, "name.c9s"), []byte(unpadded), 0o600); err != nil {
		t.Fatal(err)
	}
	s := unlock()
	n := nodeNamed(t, s, "/"+long.clearName)
	if n.ciphertextKey != newFolder+"contents.c9r" {
		t.Fatalf("key %s", n.ciphertextKey)
	}
	if got := readAll(t, s, "/"+long.clearName); got == "" {
		t.Fatal("empty content")
	}
	if err := s.DeleteFile("/" + long.clearName); err != nil {
		t.Fatal(err)
	}
	if exists(root, newFolder+"contents.c9r") {
		t.Fatal("stored long-name object not deleted")
	}
}

func TestPaddedAndUnpaddedTwinsShowOnceNewestWins(t *testing.T) {
	root, unlock := unpaddedVault(t)
	s0 := unlock()
	padded := nodeNamed(t, s0, "/hello.txt").ciphertextKey
	todo := nodeNamed(t, s0, "/notes/todo.md").ciphertextKey
	twin := twinKey(padded)
	data, _ := os.ReadFile(filepath.Join(root, todo))
	// Content encryption is not bound to the name: todo.md's ciphertext opens as hello.txt.
	if err := os.WriteFile(filepath.Join(root, twin), data, 0o600); err != nil {
		t.Fatal(err)
	}
	old := time.Now().Add(-time.Hour)
	_ = os.Chtimes(filepath.Join(root, padded), old, old)
	var logged string
	Logf = func(f string, a ...any) { logged = f }
	t.Cleanup(func() { Logf = defaultLogf })

	s := unlock()
	entries, _ := s.List("/", false)
	count := 0
	for _, e := range entries {
		if e.Name == "/hello.txt" {
			count++
		}
	}
	if count != 1 {
		t.Fatalf("hello.txt listed %d times", count)
	}
	if logged == "" {
		t.Fatal("duplicate should be logged")
	}
	if got := readAll(t, s, "/hello.txt"); got != "buy milk\nwalk the dog\n" {
		t.Fatalf("newest twin should win, got %q", got)
	}
	if err := s.DeleteFile("/hello.txt"); err != nil {
		t.Fatal(err)
	}
	if exists(root, padded) || exists(root, twin) {
		t.Fatal("delete must remove both spellings")
	}
}
