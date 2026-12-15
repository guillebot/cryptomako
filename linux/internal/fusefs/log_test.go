package fusefs

import (
	"context"
	"fmt"
	"strings"
	"syscall"
	"testing"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/vault"
)

// L8: a failed upload leaves one plain error line in the log.
func TestRegressionFailedUploadIsLogged(t *testing.T) {
	pass := "upload-log"
	rootDir := t.TempDir()
	s, err := vault.CreateFormat8(rootDir, pass)
	if err != nil {
		t.Fatal(err)
	}
	if err := s.PutFile("/x.txt", []byte("old")); err != nil {
		t.Fatal(err)
	}
	s.Close()
	chmodTree(t, rootDir, 0555)
	t.Cleanup(func() { chmodTree(t, rootDir, 0755) })

	s2, err := vault.Unlock(config.Config{LocalRoot: rootDir, Passphrase: pass})
	if err != nil {
		t.Fatal(err)
	}
	defer s2.Close()
	var lines []string
	old := Logf
	Logf = func(f string, a ...any) { lines = append(lines, fmt.Sprintf(f, a...)) }
	t.Cleanup(func() { Logf = old })

	fn := testFile(s2, "/x.txt", nil)
	fn.data = []byte("old")
	fh := &openFile{node: fn, data: []byte("new-data"), dirty: true}
	if errno := fn.Flush(context.Background(), fh); errno != syscall.EIO {
		t.Fatalf("want EIO got %v", errno)
	}
	if len(lines) != 1 || !strings.Contains(lines[0], "upload of /x.txt failed") {
		t.Fatalf("want one plain error line, got %q", lines)
	}
}
