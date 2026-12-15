package vault

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestRenameEdgeCases(t *testing.T) {
	root, unlock := unpaddedVault(t)
	s := unlock()

	if err := s.RenameNoReplace("/hello.txt", "/notes/todo.md"); !errors.Is(err, ErrExists) {
		t.Fatalf("no-replace over a file: %v", err)
	}
	if err := s.Rename("/notes", "/bin"); !errors.Is(err, ErrNotEmpty) {
		t.Fatalf("dir over non-empty dir: %v", err)
	}
	if err := s.Rename("/notes", "/notes/sub"); !errors.Is(err, ErrInvalid) {
		t.Fatalf("dir into itself: %v", err)
	}
	if err := s.Rename("/hello.txt", "/bin"); err == nil {
		t.Fatal("file over a dir must fail")
	}
	if err := s.Rename("/missing", "/x"); !errors.Is(err, ErrNotFound) {
		t.Fatalf("missing source: %v", err)
	}

	// A folder rename moves only dir.c9r: the contents keep their objects.
	before := map[string]bool{}
	_ = filepath.Walk(root, func(p string, info os.FileInfo, err error) error {
		if err == nil && !info.IsDir() && !strings.HasSuffix(p, "dir.c9r") {
			before[p] = true
		}
		return nil
	})
	todoKey := nodeNamed(t, s, "/notes/todo.md").ciphertextKey
	if err := s.Rename("/notes", "/archive"); err != nil {
		t.Fatal(err)
	}
	if !exists(root, todoKey) {
		t.Fatal("folder contents were rewritten")
	}
	if got := readAll(t, s, "/archive/todo.md"); got != "buy milk\nwalk the dog\n" {
		t.Fatalf("moved folder content %q", got)
	}

	// Long names: rename to and from a .c9s name.
	long := strings.Repeat("l", 200) + ".txt"
	if err := s.Rename("/hello.txt", "/"+long); err != nil {
		t.Fatal(err)
	}
	if n := nodeNamed(t, s, "/"+long); !strings.HasSuffix(n.cipherName, ".c9s") {
		t.Fatalf("not shortened: %s", n.cipherName)
	}
	if err := s.Rename("/"+long, "/short.txt"); err != nil {
		t.Fatal(err)
	}
	if got := readAll(t, s, "/short.txt"); got != "hello cryptomako\n" {
		t.Fatalf("content after long-name round trip %q", got)
	}
	if _, err := s.resolve("/" + long); err == nil {
		t.Fatal("old long name still resolves")
	}
}
