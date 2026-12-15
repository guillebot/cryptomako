package vault

import (
	"bytes"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/s3"
	"github.com/guillebot/cryptomako/linux/internal/s3/s3test"
)

const fakePassword = "fake-s3-test-password"

// fakeS3Store wires an s3Store to an in-memory TLS S3 server under prefix.
func fakeS3Store(t *testing.T, prefix string) (*s3test.Server, *s3Store, config.Config) {
	t.Helper()
	srv := s3test.New("vault")
	t.Cleanup(srv.Close)
	cfg := config.Config{Endpoint: srv.URL, Region: "us-east-1", Bucket: "vault", Prefix: prefix, AccessKey: "AK", SecretKey: "SK", PathStyle: true, Passphrase: fakePassword}
	c, err := s3.New(s3.Settings{Endpoint: cfg.Endpoint, Region: cfg.Region, Bucket: cfg.Bucket, AccessKey: cfg.AccessKey, SecretKey: cfg.SecretKey})
	if err != nil {
		t.Fatal(err)
	}
	c.SetHTTPClient(srv.Client())
	return srv, newS3StoreFrom(c, prefix), cfg
}

func readAll(t *testing.T, s *Session, p string) string {
	t.Helper()
	r, err := s.Open(p)
	if err != nil {
		t.Fatalf("open %s: %v", p, err)
	}
	defer r.Close()
	b, err := io.ReadAll(r)
	if err != nil {
		t.Fatal(err)
	}
	return string(b)
}

func TestS3StoreCreateWriteRenameDeleteOverFakeS3(t *testing.T) {
	srv, store, cfg := fakeS3Store(t, "team/vault")
	if p, _, err := ProbeVault(store); err != nil || p != ProbeEmpty {
		t.Fatalf("probe empty: %v %v", p, err)
	}
	s, err := createVaultWithCost(store, cfg, fakePassword, fakePassword, cfg.Bucket, 1<<10)
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	for _, k := range srv.Keys() {
		if !strings.HasPrefix(k, "team/vault/") {
			t.Fatalf("object outside the prefix: %s", k)
		}
		if strings.Contains(k, WriteCheckPrefix) {
			t.Fatalf("write-check object left behind: %s", k)
		}
	}
	if p, _, err := ProbeVault(store); err != nil || p != ProbeExistingVault {
		t.Fatalf("probe existing: %v %v", p, err)
	}

	if err := s.PutFile("/Docs/report.txt", []byte("TOP-SECRET-CONTENT")); err != nil {
		t.Fatal(err)
	}
	if err := s.PutFile("/"+strings.Repeat("x", 200)+".txt", []byte("long")); err != nil {
		t.Fatal(err)
	}
	for _, k := range srv.Keys() {
		obj, _ := srv.Object(k)
		if strings.Contains(k, "report") || strings.Contains(k, "Docs") || bytes.Contains(obj, []byte("TOP-SECRET")) {
			t.Fatalf("cleartext leaked into the bucket: %s", k)
		}
	}
	if got := readAll(t, s, "/Docs/report.txt"); got != "TOP-SECRET-CONTENT" {
		t.Fatalf("read back %q", got)
	}

	// Reopen with a fresh unlock: everything is in the bucket, nothing local.
	s2, err := UnlockStore(cfg, store)
	if err != nil {
		t.Fatal(err)
	}
	defer s2.Close()
	entries, err := s2.List("/", true)
	if err != nil {
		t.Fatal(err)
	}
	var names []string
	for _, e := range entries {
		names = append(names, e.Name)
	}
	sort.Strings(names)
	if len(names) != 3 {
		t.Fatalf("listing %v", names)
	}

	if err := s2.Rename("/Docs", "/Archive"); err != nil {
		t.Fatal(err)
	}
	if got := readAll(t, s2, "/Archive/report.txt"); got != "TOP-SECRET-CONTENT" {
		t.Fatalf("after dir rename %q", got)
	}
	if _, err := s2.Open("/Docs/report.txt"); err == nil {
		t.Fatal("old path still readable after rename")
	}
	if err := s2.DeletePath("/Archive"); err != nil {
		t.Fatal(err)
	}
	if _, err := s2.Open("/Archive/report.txt"); err == nil {
		t.Fatal("deleted file still readable")
	}
}

func TestS3StoreWrongPasswordAndMissingVault(t *testing.T) {
	_, store, cfg := fakeS3Store(t, "")
	if _, err := UnlockStore(cfg, store); err == nil {
		t.Fatal("unlock of an empty bucket must fail")
	}
	s, err := createVaultWithCost(store, cfg, fakePassword, fakePassword, cfg.Bucket, 1<<10)
	if err != nil {
		t.Fatal(err)
	}
	s.Close()
	bad := cfg
	bad.Passphrase = "not-the-password"
	if _, err := UnlockStore(bad, store); err == nil {
		t.Fatal("wrong password must fail")
	}
	empty := cfg
	empty.Passphrase = ""
	if _, err := UnlockStore(empty, store); err == nil {
		t.Fatal("empty password must fail")
	}
}

func TestS3StoreFailClosedWrites(t *testing.T) {
	srv, store, cfg := fakeS3Store(t, "p/")
	s, err := createVaultWithCost(store, cfg, fakePassword, fakePassword, cfg.Bucket, 1<<10)
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	srv.SetFail(func(r *http.Request) (int, string) {
		if r.Method == http.MethodPut || r.Method == http.MethodDelete {
			return 500, "<Error><Code>InternalError</Code><Message>boom</Message></Error>"
		}
		return 0, ""
	})
	if err := s.PutFile("/a.txt", []byte("x")); err == nil {
		t.Fatal("PutFile must fail when the bucket refuses the PUT")
	}
	if _, err := s.Open("/a.txt"); err == nil {
		t.Fatal("a failed PUT must not look like a saved file")
	}
}

func TestS3StoreCreateRefusesNonEmptyAndReadOnlyKeys(t *testing.T) {
	srv, store, cfg := fakeS3Store(t, "")
	srv.SetObject("vault.cryptomator", []byte("x"))
	if _, err := createVaultWithCost(store, cfg, fakePassword, fakePassword, cfg.Bucket, 1<<10); err == nil {
		t.Fatal("create over existing vault files must be refused")
	}
	srv2, store2, cfg2 := fakeS3Store(t, "")
	srv2.SetFail(func(r *http.Request) (int, string) {
		if r.Method == http.MethodPut {
			return 403, "<Error><Code>AccessDenied</Code><Message>read-only key</Message></Error>"
		}
		return 0, ""
	})
	_, err := createVaultWithCost(store2, cfg2, fakePassword, fakePassword, cfg2.Bucket, 1<<10)
	if err == nil {
		t.Fatal("create with a read-only key must fail before writing the vault")
	}
	if len(srv2.Keys()) != 0 {
		t.Fatalf("read-only create left objects: %v", srv2.Keys())
	}
}

func TestS3StoreBackUpVaultKey(t *testing.T) {
	_, store, cfg := fakeS3Store(t, "")
	s, err := createVaultWithCost(store, cfg, fakePassword, fakePassword, cfg.Bucket, 1<<10)
	if err != nil {
		t.Fatal(err)
	}
	s.Close()
	dir, err := BackUpVaultKey(store, "My Vault", t.TempDir(), time.Date(2026, 12, 15, 18, 0, 0, 0, time.UTC))
	if err != nil {
		t.Fatal(err)
	}
	for _, n := range []string{"masterkey.cryptomator", "vault.cryptomator"} {
		st, err := os.Stat(filepath.Join(dir, n))
		if err != nil {
			t.Fatal(err)
		}
		if st.Mode().Perm() != 0o600 {
			t.Fatalf("%s mode %v, want 0600", n, st.Mode().Perm())
		}
	}
}

func TestS3StoreWipeSecrets(t *testing.T) {
	srv, store, _ := fakeS3Store(t, "")
	store.WipeSecrets()
	var nilStore *s3Store
	nilStore.WipeSecrets()
	_ = store.Exists("x")
	if !strings.Contains(srv.LastAuth(), "Credential=/") {
		t.Fatalf("access key still used after WipeSecrets: %q", srv.LastAuth())
	}
}

// Known bug (review L2): POSIX rename replaces an existing target; Session.Rename refuses.
func TestKnownBugRenameOverExistingFile(t *testing.T) {
	knownBug(t, "L2", "Session.Rename refuses an existing target (writes.go:610), so editor-style saves fail")
	_, store, cfg := fakeS3Store(t, "")
	s, err := createVaultWithCost(store, cfg, fakePassword, fakePassword, cfg.Bucket, 1<<10)
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	_ = s.PutFile("/doc.txt", []byte("old"))
	_ = s.PutFile("/.doc.txt.swp", []byte("new"))
	if err := s.Rename("/.doc.txt.swp", "/doc.txt"); err != nil {
		t.Fatalf("rename over existing file: %v", err)
	}
	if got := readAll(t, s, "/doc.txt"); got != "new" {
		t.Fatalf("doc.txt = %q, want new", got)
	}
}
