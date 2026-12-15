package fusefs

// Live-mount tests: they mount a real FUSE filesystem (needs /dev/fuse and
// fusermount3) and skip cleanly where that is not available.

import (
	"bytes"
	"encoding/pem"
	"errors"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"syscall"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/s3/s3test"
	"github.com/guillebot/cryptomako/linux/internal/vault"
)

var fakeS3 *s3test.Server

func TestMain(m *testing.M) {
	// One fake S3 for the package; its CA goes into SSL_CERT_FILE before any TLS
	// verification so vault.OpenStore (system trust) accepts it.
	fakeS3 = s3test.New("vault")
	dir, err := os.MkdirTemp("", "cm-fusefs-ca-")
	if err == nil {
		ca := filepath.Join(dir, "ca.pem")
		_ = os.WriteFile(ca, pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: fakeS3.Certificate().Raw}), 0o600)
		_ = os.Setenv("SSL_CERT_FILE", ca)
	}
	code := m.Run()
	fakeS3.Close()
	_ = os.RemoveAll(dir)
	os.Exit(code)
}

func knownBug(t *testing.T, id, what string) {
	t.Helper()
	if os.Getenv("CRYPTOMAKO_KNOWN_BUGS") == "" {
		t.Skipf("known bug, see review %s: %s (run with CRYPTOMAKO_KNOWN_BUGS=1)", id, what)
	}
}

// mountSession mounts s at a temp dir; skips when FUSE is unavailable.
func mountSession(t *testing.T, s *vault.Session, rw bool) (string, *Mounted) {
	t.Helper()
	if _, err := os.Stat("/dev/fuse"); err != nil {
		t.Skip("no /dev/fuse on this host")
	}
	mp := t.TempDir()
	m, err := Start(mp, s, Options{ReadWrite: rw})
	if err != nil {
		t.Skipf("FUSE mount not possible here: %v", err)
	}
	t.Cleanup(func() {
		select {
		case <-m.Done():
		default:
			_ = m.Unmount()
		}
	})
	return mp, m
}

func localVault(t *testing.T) *vault.Session {
	t.Helper()
	s := unlockTempVault(t) // has /hello.txt
	t.Cleanup(func() { _ = s.Close() })
	return s
}

var s3Seq atomic.Int64

// s3Vault creates a vault on the fake S3 under a fresh prefix.
func s3Vault(t *testing.T) (*vault.Session, string) {
	t.Helper()
	prefix := "t" + strings.ReplaceAll(t.Name(), "/", "_") + "-" + time.Now().Format("150405.000000") + "/"
	cfg := config.Config{Endpoint: fakeS3.URL, Region: "us-east-1", Bucket: "vault", Prefix: prefix, AccessKey: "AK", SecretKey: "SK", PathStyle: true, Passphrase: "fusefs-s3-password"}
	store, err := vault.OpenStore(cfg)
	if err != nil {
		t.Fatal(err)
	}
	s, err := vault.CreateVault(store, cfg, cfg.Passphrase, cfg.Passphrase, cfg.Bucket)
	if err != nil {
		t.Fatalf("create on fake S3: %v", err)
	}
	t.Cleanup(func() { _ = s.Close(); fakeS3.SetFail(nil) })
	return s, prefix
}

func readVault(t *testing.T, s *vault.Session, p string) (string, error) {
	t.Helper()
	r, err := s.Open(p)
	if err != nil {
		return "", err
	}
	defer r.Close()
	var b bytes.Buffer
	_, err = b.ReadFrom(r)
	return b.String(), err
}

func TestLiveMountReadOnly(t *testing.T) {
	s := localVault(t)
	mp, m := mountSession(t, s, false)
	got, err := os.ReadFile(filepath.Join(mp, "hello.txt"))
	if err != nil || string(got) != "hello cryptomako\n" {
		t.Fatalf("read: %q %v", got, err)
	}
	ents, err := os.ReadDir(mp)
	if err != nil || len(ents) != 1 || ents[0].Name() != "hello.txt" {
		t.Fatalf("readdir: %v %v", ents, err)
	}
	st, err := os.Stat(filepath.Join(mp, "hello.txt"))
	if err != nil || st.Size() != int64(len("hello cryptomako\n")) || st.Mode().Perm()&0o222 != 0 {
		t.Fatalf("stat: %v %v", st, err)
	}
	if _, err := os.Stat(filepath.Join(mp, "missing")); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("missing: %v", err)
	}
	for name, op := range map[string]func() error{
		"create": func() error { return os.WriteFile(filepath.Join(mp, "new.txt"), []byte("x"), 0o644) },
		"mkdir":  func() error { return os.Mkdir(filepath.Join(mp, "d"), 0o755) },
		"remove": func() error { return os.Remove(filepath.Join(mp, "hello.txt")) },
		"rename": func() error { return os.Rename(filepath.Join(mp, "hello.txt"), filepath.Join(mp, "x.txt")) },
	} {
		if err := op(); err == nil {
			t.Errorf("%s succeeded on a read-only mount", name)
		}
	}
	if err := m.Unmount(); err != nil {
		t.Fatal(err)
	}
	select {
	case <-m.Done():
	case <-time.After(5 * time.Second):
		t.Fatal("Done not closed after Unmount")
	}
}

func TestLiveMountReadWriteLifecycle(t *testing.T) {
	s := localVault(t)
	mp, m := mountSession(t, s, true)
	p := func(n string) string { return filepath.Join(mp, n) }

	if err := os.WriteFile(p("a.txt"), []byte("alpha"), 0o644); err != nil {
		t.Fatal(err)
	}
	if got, _ := readVault(t, s, "/a.txt"); got != "alpha" {
		t.Fatalf("vault after write: %q", got)
	}
	if err := os.MkdirAll(p("dir/sub"), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(p("dir/sub/n.txt"), []byte("nested"), 0o644); err != nil {
		t.Fatal(err)
	}
	// Overwrite through an open handle with an explicit fsync.
	f, err := os.OpenFile(p("a.txt"), os.O_RDWR, 0)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := f.WriteAt([]byte("ALPHA"), 0); err != nil {
		t.Fatal(err)
	}
	if err := f.Sync(); err != nil {
		t.Fatal(err)
	}
	if err := f.Truncate(3); err != nil {
		t.Fatal(err)
	}
	if err := f.Close(); err != nil {
		t.Fatal(err)
	}
	if got, _ := readVault(t, s, "/a.txt"); got != "ALP" {
		t.Fatalf("after ftruncate: %q", got)
	}
	// Truncate by path (Setattr without a handle), growing the file.
	if err := os.Truncate(p("a.txt"), 5); err != nil {
		t.Fatal(err)
	}
	if got, _ := readVault(t, s, "/a.txt"); got != "ALP\x00\x00" {
		t.Fatalf("after truncate by path: %q", got)
	}
	// Rename file (same dir and across dirs), then a directory.
	if err := os.Rename(p("a.txt"), p("b.txt")); err != nil {
		t.Fatal(err)
	}
	if err := os.Rename(p("b.txt"), p("dir/b.txt")); err != nil {
		t.Fatal(err)
	}
	if err := os.Rename(p("dir"), p("moved")); err != nil {
		t.Fatal(err)
	}
	if got, err := readVault(t, s, "/moved/sub/n.txt"); err != nil || got != "nested" {
		t.Fatalf("after dir rename: %q %v", got, err)
	}
	if _, err := readVault(t, s, "/dir/sub/n.txt"); err == nil {
		t.Fatal("old directory still present")
	}
	// unlink + rmdir (rmdir of a non-empty dir is TestKnownBugRmdirIsRecursive).
	if err := os.Remove(p("moved/sub/n.txt")); err != nil {
		t.Fatal(err)
	}
	if err := os.Remove(p("moved/sub")); err != nil {
		t.Fatal(err)
	}
	if got := m.Tracker.Pending(); got != 0 {
		t.Fatalf("pending uploads after clean writes: %d", got)
	}
	if n := len(m.Tracker.Unsynced()); n != 0 {
		t.Fatalf("unsynced buffers: %d", n)
	}
}

func TestLiveMountS3UploadFailureIsReportedAndKept(t *testing.T) {
	s, _ := s3Vault(t)
	mp, m := mountSession(t, s, true)
	if err := os.WriteFile(filepath.Join(mp, "keep.txt"), []byte("v1"), 0o644); err != nil {
		t.Fatal(err)
	}
	fakeS3.SetFail(func(r *http.Request) (int, string) {
		if r.Method == http.MethodPut {
			return 503, "<Error><Code>ServiceUnavailable</Code><Message>down</Message></Error>"
		}
		return 0, ""
	})
	f, err := os.OpenFile(filepath.Join(mp, "keep.txt"), os.O_WRONLY, 0)
	if err != nil {
		t.Fatal(err)
	}
	_, _ = f.WriteAt([]byte("v2"), 0)
	if err := f.Close(); err == nil {
		t.Fatal("close must report the failed upload (fail-closed)")
	}
	if m.Tracker.Pending() == 0 {
		t.Fatal("the failed write should stay pending")
	}
	un := m.Tracker.Unsynced()
	if string(un["/keep.txt"]) != "v2" {
		t.Fatalf("unsynced buffer = %q", un["/keep.txt"])
	}
	if got, _ := readVault(t, s, "/keep.txt"); got != "v1" {
		t.Fatalf("remote changed despite failure: %q", got)
	}
	fakeS3.SetFail(nil)
	if ok := m.Tracker.RetryDirty(); ok != 1 || m.Tracker.Pending() != 0 {
		t.Fatalf("retry: ok=%d pending=%d", ok, m.Tracker.Pending())
	}
	if got, _ := readVault(t, s, "/keep.txt"); got != "v2" {
		t.Fatalf("after retry: %q", got)
	}
	m.Tracker.WipeCaches()
}

// --- Known bugs from the Phase 1 review (skipped unless CRYPTOMAKO_KNOWN_BUGS=1) ---

func TestKnownBugAppendOverwritesStart(t *testing.T) {
	knownBug(t, "L1", "O_APPEND is ignored, so '>>' overwrites the start of the file (fs.go:331, :389)")
	s := localVault(t)
	mp, _ := mountSession(t, s, true)
	p := filepath.Join(mp, "app.txt")
	if err := os.WriteFile(p, []byte("HELLO-WORLD"), 0o644); err != nil {
		t.Fatal(err)
	}
	f, err := os.OpenFile(p, os.O_WRONLY|os.O_APPEND, 0)
	if err != nil {
		t.Fatal(err)
	}
	_, _ = f.Write([]byte("XY"))
	if err := f.Close(); err != nil {
		t.Fatal(err)
	}
	if got, _ := readVault(t, s, "/app.txt"); got != "HELLO-WORLDXY" {
		t.Fatalf("after append: %q, want HELLO-WORLDXY", got)
	}
}

func TestKnownBugRenameOverExistingFails(t *testing.T) {
	knownBug(t, "L2", "rename onto an existing file returns EIO, so editor saves fail (writes.go:610)")
	s := localVault(t)
	mp, _ := mountSession(t, s, true)
	_ = os.WriteFile(filepath.Join(mp, "doc.txt"), []byte("old"), 0o644)
	_ = os.WriteFile(filepath.Join(mp, ".doc.txt.swp"), []byte("new"), 0o644)
	if err := os.Rename(filepath.Join(mp, ".doc.txt.swp"), filepath.Join(mp, "doc.txt")); err != nil {
		t.Fatalf("rename over existing: %v", err)
	}
	if got, _ := readVault(t, s, "/doc.txt"); got != "new" {
		t.Fatalf("doc.txt = %q", got)
	}
}

func TestKnownBugStalePathAfterRename(t *testing.T) {
	knownBug(t, "L3", "nodes keep their old path after rename; writes through an open handle go to the old name (fs.go:250)")
	s := localVault(t)
	mp, _ := mountSession(t, s, true)
	a, b := filepath.Join(mp, "a.txt"), filepath.Join(mp, "b.txt")
	_ = os.WriteFile(a, []byte("AAAA"), 0o644)
	f, err := os.OpenFile(a, os.O_RDWR, 0)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.Rename(a, b); err != nil {
		t.Fatal(err)
	}
	_, _ = f.WriteAt([]byte("ZZ"), 4)
	_ = f.Close()
	if _, err := readVault(t, s, "/a.txt"); err == nil {
		t.Error("old name a.txt came back after the write")
	}
	if got, _ := readVault(t, s, "/b.txt"); got != "AAAAZZ" {
		t.Errorf("b.txt = %q, want AAAAZZ", got)
	}
}

func TestKnownBugTruncateUploadsEmptyFileFirst(t *testing.T) {
	knownBug(t, "L6", "O_TRUNC uploads an empty object at open; if the next upload fails the remote file is left empty (fs.go:343)")
	s, _ := s3Vault(t)
	mp, _ := mountSession(t, s, true)
	p := filepath.Join(mp, "report.txt")
	if err := os.WriteFile(p, []byte("precious"), 0o644); err != nil {
		t.Fatal(err)
	}
	var puts atomic.Int32
	fakeS3.SetFail(func(r *http.Request) (int, string) {
		if r.Method == http.MethodPut && puts.Add(1) > 1 {
			return 503, "<Error><Code>ServiceUnavailable</Code><Message>network dropped</Message></Error>"
		}
		return 0, ""
	})
	f, err := os.OpenFile(p, os.O_WRONLY|os.O_TRUNC, 0)
	if err == nil {
		_, _ = f.Write([]byte("replacement"))
		_ = f.Close()
	}
	fakeS3.SetFail(nil)
	if got, _ := readVault(t, s, "/report.txt"); got != "precious" && got != "replacement" {
		t.Fatalf("remote file is %q after a failed overwrite (want old or new content, never empty)", got)
	}
}

func TestKnownBugStatDownloadsWholeFile(t *testing.T) {
	knownBug(t, "L4", "Getattr downloads and decrypts the whole file to report its size (fs.go:313)")
	s, _ := s3Vault(t)
	if err := s.PutFile("/big.bin", bytes.Repeat([]byte{7}, 256<<10)); err != nil {
		t.Fatal(err)
	}
	mp, _ := mountSession(t, s, false)
	before := fakeS3.Requests("GET")
	ents, err := os.ReadDir(mp)
	if err != nil || len(ents) != 1 {
		t.Fatal(ents, err)
	}
	afterList := fakeS3.Requests("GET")
	if _, err := os.Stat(filepath.Join(mp, "big.bin")); err != nil {
		t.Fatal(err)
	}
	if extra := fakeS3.Requests("GET") - afterList; extra > 1 {
		t.Fatalf("stat issued %d GETs (list issued %d); size should come from the listing", extra, afterList-before)
	}
}

func TestKnownBugOwnerAndMtime(t *testing.T) {
	knownBug(t, "L9", "files report uid 0 and a 1970 mtime because Getattr only sets mode and size (fs.go:313)")
	s := localVault(t)
	mp, _ := mountSession(t, s, false)
	st, err := os.Stat(filepath.Join(mp, "hello.txt"))
	if err != nil {
		t.Fatal(err)
	}
	sys := st.Sys().(*syscall.Stat_t)
	if int(sys.Uid) != os.Getuid() {
		t.Errorf("uid %d, want %d", sys.Uid, os.Getuid())
	}
	if st.ModTime().Year() < 2000 {
		t.Errorf("mtime %v", st.ModTime())
	}
}

func TestKnownBugRmdirIsRecursive(t *testing.T) {
	knownBug(t, "L11", "rmdir on a non-empty folder deletes everything in it instead of failing with ENOTEMPTY (fs.go:238 calls DeletePath recursively)")
	s := localVault(t)
	mp, _ := mountSession(t, s, true)
	_ = os.MkdirAll(filepath.Join(mp, "keep"), 0o755)
	_ = os.WriteFile(filepath.Join(mp, "keep", "important.txt"), []byte("data"), 0o644)
	err := syscall.Rmdir(filepath.Join(mp, "keep"))
	if !errors.Is(err, syscall.ENOTEMPTY) {
		t.Errorf("rmdir of a non-empty folder: err=%v, want ENOTEMPTY", err)
	}
	if got, err := readVault(t, s, "/keep/important.txt"); err != nil || got != "data" {
		t.Errorf("file inside the folder is gone after rmdir: %q %v", got, err)
	}
}
