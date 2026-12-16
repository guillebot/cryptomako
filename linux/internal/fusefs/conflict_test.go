package fusefs

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// An edit to a file that changed on another device meanwhile keeps the server's
// version and saves ours as "name (Conflict from <device> YYYY-MM-DD HHmm).ext".
func TestLiveMountEditConflictMakesConflictCopy(t *testing.T) {
	s, _ := s3Vault(t)
	mp, _ := mountSession(t, s, true)
	p := filepath.Join(mp, "notes.txt")
	if err := os.WriteFile(p, []byte("base"), 0o644); err != nil {
		t.Fatal(err)
	}
	f, err := os.OpenFile(p, os.O_RDWR, 0)
	if err != nil {
		t.Fatal(err)
	}
	buf := make([]byte, 4)
	_, _ = f.Read(buf)
	// Another device changes the file.
	if err := s.PutFile("/notes.txt", []byte("theirs")); err != nil {
		t.Fatal(err)
	}
	if _, err := f.WriteAt([]byte("OURS"), 0); err != nil {
		t.Fatal(err)
	}
	if err := f.Close(); err != nil {
		t.Fatalf("close: %v", err)
	}
	if got, _ := readVault(t, s, "/notes.txt"); got != "theirs" {
		t.Fatalf("server copy overwritten: %q", got)
	}
	entries, err := s.List("/", false)
	if err != nil {
		t.Fatal(err)
	}
	var copyPath string
	for _, e := range entries {
		if strings.HasPrefix(e.Name, "/notes (Conflict from ") && strings.HasSuffix(e.Name, ").txt") {
			copyPath = e.Name
		}
	}
	if copyPath == "" {
		t.Fatalf("no conflict copy in %v", entries)
	}
	if got, _ := readVault(t, s, copyPath); got != "OURS" {
		t.Fatalf("conflict copy holds %q", got)
	}
}
