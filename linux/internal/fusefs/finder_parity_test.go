package fusefs

import (
	"context"
	"path/filepath"
	"sort"
	"testing"

	"github.com/guillebot/cryptomako/linux/internal/vault"
)

// Enumeration coverage for the Linux FUSE view, mirroring the macOS Finder
// integration tests: root and nested listing, names with spaces and unicode,
// and listing after rename, move and delete. Node callbacks that attach new
// inodes (Mkdir, Lookup) need a live mount, so folders are created through the
// vault session and read back through dirNode.Readdir, which needs no mount.

func readdirNames(t *testing.T, d *dirNode) []string {
	t.Helper()
	stream, errno := d.Readdir(context.Background())
	if errno != 0 {
		t.Fatalf("Readdir errno=%v", errno)
	}
	var names []string
	for stream.HasNext() {
		de, errn := stream.Next()
		if errn != 0 {
			t.Fatalf("Next errno=%v", errn)
		}
		names = append(names, de.Name)
	}
	sort.Strings(names)
	return names
}

func listNames(t *testing.T, s *vault.Session, p string) []string {
	t.Helper()
	entries, err := s.List(p, false)
	if err != nil {
		t.Fatalf("List %s: %v", p, err)
	}
	var names []string
	for _, e := range entries {
		names = append(names, filepath.Base(e.Name))
	}
	sort.Strings(names)
	return names
}

func equalNames(a []string, b ...string) bool {
	sort.Strings(b)
	if len(a) != len(b) {
		return false
	}
	for i := range a {
		if a[i] != b[i] {
			return false
		}
	}
	return true
}

func TestFUSERootReaddirShowsFoldersAndFiles(t *testing.T) {
	s := unlockTempVault(t)
	defer s.Close()
	if err := s.EnsureDir("/Backups"); err != nil {
		t.Fatal(err)
	}
	if err := s.EnsureDir("/delte me test"); err != nil {
		t.Fatal(err)
	}
	root := NewCleartextRoot(s, true).(*dirNode)
	if got := readdirNames(t, root); !equalNames(got, "Backups", "delte me test", "hello.txt") {
		t.Errorf("root = %v", got)
	}
}

func TestFUSENestedListingThroughSession(t *testing.T) {
	s := unlockTempVault(t)
	defer s.Close()
	for _, d := range []string{"/L1", "/L1/L2", "/L1/L2/L3"} {
		if err := s.EnsureDir(d); err != nil {
			t.Fatalf("Mkdir %s: %v", d, err)
		}
	}
	if err := s.PutFile("/L1/L2/L3/leaf ñ.txt", []byte("leaf")); err != nil {
		t.Fatal(err)
	}
	if got := listNames(t, s, "/L1"); !equalNames(got, "L2") {
		t.Errorf("L1 = %v", got)
	}
	if got := listNames(t, s, "/L1/L2"); !equalNames(got, "L3") {
		t.Errorf("L2 = %v", got)
	}
	if got := listNames(t, s, "/L1/L2/L3"); !equalNames(got, "leaf ñ.txt") {
		t.Errorf("L3 = %v", got)
	}
}

func TestFUSEListingAfterRenameMoveAndDelete(t *testing.T) {
	s := unlockTempVault(t)
	defer s.Close()
	root := NewCleartextRoot(s, true).(*dirNode)
	for _, d := range []string{"/Before", "/Before/child", "/Dest"} {
		if err := s.EnsureDir(d); err != nil {
			t.Fatal(err)
		}
	}
	if err := s.Rename("/Before", "/After"); err != nil {
		t.Fatalf("rename folder: %v", err)
	}
	if got := readdirNames(t, root); !equalNames(got, "After", "Dest", "hello.txt") {
		t.Errorf("root after rename = %v", got)
	}
	if got := listNames(t, s, "/After"); !equalNames(got, "child") {
		t.Errorf("renamed folder lost children: %v", got)
	}
	if err := s.Rename("/After/child", "/Dest/child"); err != nil {
		t.Fatalf("move folder: %v", err)
	}
	if got := listNames(t, s, "/Dest"); !equalNames(got, "child") {
		t.Errorf("Dest = %v", got)
	}
	if got := listNames(t, s, "/After"); len(got) != 0 {
		t.Errorf("After = %v, want empty", got)
	}
	if err := s.RemoveDir("/After"); err != nil {
		t.Fatalf("rmdir: %v", err)
	}
	if got := readdirNames(t, root); !equalNames(got, "Dest", "hello.txt") {
		t.Errorf("root after rmdir = %v", got)
	}
}

func TestFUSEMkdirExistingDoesNotDuplicate(t *testing.T) {
	s := unlockTempVault(t)
	defer s.Close()
	if err := s.EnsureDir("/Backups"); err != nil {
		t.Fatal(err)
	}
	// The FUSE Mkdir checks Stat first and answers EEXIST; EnsureDir itself is idempotent.
	if err := s.EnsureDir("/Backups"); err != nil {
		t.Fatalf("EnsureDir again: %v", err)
	}
	root := NewCleartextRoot(s, true).(*dirNode)
	if got := readdirNames(t, root); !equalNames(got, "Backups", "hello.txt") {
		t.Errorf("root = %v (duplicate or lost folder)", got)
	}
}
