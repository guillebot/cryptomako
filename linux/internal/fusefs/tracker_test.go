package fusefs

import (
	"context"
	"os"
	"path/filepath"
	"syscall"
	"testing"

	"github.com/guillebot/cryptomako/linux/internal/vault"
)

func TestTrackerKeepsFailedUploadsUntilRetry(t *testing.T) {
	root := t.TempDir()
	s, err := vault.CreateFormat8(root, "tracker-test-password")
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	tr := NewTracker()
	fn := &fileNode{session: s, clearPath: "/new.txt", rw: true, tracker: tr, loaded: true}
	tr.addNode(fn)
	of := &openFile{node: fn}
	ctx := context.Background()

	// Block uploads: replace the ciphertext tree with a plain file.
	d := filepath.Join(root, "d")
	if err := os.Rename(d, d+".bak"); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(d, []byte("x"), 0o600); err != nil {
		t.Fatal(err)
	}
	if _, errno := fn.Write(ctx, of, []byte("unsynced"), 0); errno != 0 {
		t.Fatal(errno)
	}
	if tr.Pending() != 1 {
		t.Fatalf("pending after write = %d", tr.Pending())
	}
	if errno := fn.Flush(ctx, of); errno != syscall.EIO {
		t.Fatalf("flush must fail closed, got %v", errno)
	}
	if tr.Pending() != 1 || tr.InFlight() != 0 {
		t.Fatalf("pending=%d inflight=%d", tr.Pending(), tr.InFlight())
	}
	if tr.RetryDirty(); tr.Pending() != 1 {
		t.Fatal("retry cannot succeed while the store is broken")
	}
	un := tr.Unsynced()
	if string(un["/new.txt"]) != "unsynced" {
		t.Fatalf("unsynced = %v", un)
	}

	// Store back: retry uploads and clears.
	_ = os.Remove(d)
	if err := os.Rename(d+".bak", d); err != nil {
		t.Fatal(err)
	}
	tr.RetryDirty()
	if tr.Pending() != 0 || len(tr.Unsynced()) != 0 {
		t.Fatalf("after retry pending=%d", tr.Pending())
	}
	r, err := s.Open("/new.txt")
	if err != nil {
		t.Fatal(err)
	}
	r.Close()

	tr.WipeCaches()
	fn.mu.Lock()
	defer fn.mu.Unlock()
	if fn.loaded || len(fn.data) != 0 {
		t.Fatal("wipe must drop cached cleartext")
	}
}

func TestNilTrackerIsSafe(t *testing.T) {
	var tr *Tracker
	if tr.Pending() != 0 || tr.InFlight() != 0 || len(tr.Unsynced()) != 0 {
		t.Fatal("nil tracker")
	}
	tr.RetryDirty()
	tr.WipeCaches()
	tr.ForgetUnsynced()
}
