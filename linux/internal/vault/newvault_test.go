package vault

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
)

const testCost = 1 << 12

func TestCreateVaultRoundTripLocal(t *testing.T) {
	root := t.TempDir()
	store, err := OpenStore(config.Config{LocalRoot: root})
	if err != nil {
		t.Fatal(err)
	}
	s, err := createVaultWithCost(store, config.Config{LocalRoot: root}, "correct horse", "correct horse", "", testCost)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	if err := s.PutFile("/a.txt", []byte("hi")); err != nil {
		t.Fatal(err)
	}
	s.Close()
	s2, err := Unlock(config.Config{LocalRoot: root, Passphrase: "correct horse"})
	if err != nil {
		t.Fatalf("reopen: %v", err)
	}
	defer s2.Close()
	entries, err := s2.List("/", false)
	if err != nil || len(entries) != 1 {
		t.Fatalf("list: %v %v", entries, err)
	}
	// Root dirid.c9r is the encrypted empty dir id, not an empty file.
	rootPrefix, err := s2.cryptor.dirPrefix("")
	if err != nil {
		t.Fatal(err)
	}
	data, err := os.ReadFile(filepath.Join(root, filepath.FromSlash(strings.TrimSuffix(rootPrefix, "/")), "dirid.c9r"))
	if err != nil || len(data) == 0 {
		t.Fatalf("dirid.c9r: %d bytes, %v", len(data), err)
	}
	clear, err := s2.cryptor.DecryptContent(data)
	if err != nil || len(clear) != 0 {
		t.Fatalf("dirid.c9r decrypts to %q, %v", clear, err)
	}
	// No write-check object left behind.
	objs, _, _ := store.ListImmediate("")
	for _, o := range objs {
		if strings.HasPrefix(o, WriteCheckPrefix) {
			t.Fatalf("write check left %s", o)
		}
	}
}

func TestCreateVaultRefusesNonEmptyAndWeakPasswords(t *testing.T) {
	m := newMemStore()
	if _, err := createVaultWithCost(m, config.Config{}, "short", "short", "", testCost); !isCreateKind(err, CreateWeakPassword) {
		t.Fatalf("short password: %v", err)
	}
	if _, err := createVaultWithCost(m, config.Config{}, "long enough", "different!", "", testCost); !isCreateKind(err, CreateWeakPassword) {
		t.Fatalf("mismatch: %v", err)
	}
	_ = m.Put("masterkey.cryptomator", []byte("{}"))
	res, found, err := ProbeVault(m)
	if err != nil || res != ProbePartialVault || len(found) != 1 {
		t.Fatalf("probe partial: %v %v %v", res, found, err)
	}
	if _, err := createVaultWithCost(m, config.Config{}, "long enough", "long enough", "", testCost); !isCreateKind(err, CreateNotEmpty) {
		t.Fatalf("not empty: %v", err)
	}
	if got, _ := m.Get("masterkey.cryptomator"); string(got) != "{}" {
		t.Fatal("refusal must not touch existing files")
	}
}

func TestCreateVaultWriteCheck(t *testing.T) {
	m := newMemStore()
	m.failPut = true
	if _, err := createVaultWithCost(m, config.Config{}, "long enough", "long enough", "b", testCost); !isCreateKind(err, CreateNotWritable) {
		t.Fatalf("put denied: %v", err)
	}
	m2 := newMemStore()
	m2.failDelete = true
	_, err := createVaultWithCost(m2, config.Config{}, "long enough", "long enough", "b", testCost)
	var ce *CreateError
	if !errors.As(err, &ce) || ce.Kind != CreateNotDeletable || !strings.HasPrefix(ce.Leftover, WriteCheckPrefix) {
		t.Fatalf("delete denied: %v", err)
	}
	if m2.Exists("vault.cryptomator") || m2.Exists("masterkey.cryptomator") {
		t.Fatal("no vault files may be written after a failed write check")
	}
}

func TestProbeExistingVault(t *testing.T) {
	root := t.TempDir()
	s, err := CreateFormat8(root, "pw-probe")
	if err != nil {
		t.Fatal(err)
	}
	s.Close()
	store, _ := OpenStore(config.Config{LocalRoot: root})
	res, _, err := ProbeVault(store)
	if err != nil || res != ProbeExistingVault {
		t.Fatalf("got %v %v", res, err)
	}
	empty, _ := OpenStore(config.Config{LocalRoot: t.TempDir()})
	if res, _, _ := ProbeVault(empty); res != ProbeEmpty {
		t.Fatalf("empty dir: %v", res)
	}
}

func TestBackUpVaultKey(t *testing.T) {
	root := t.TempDir()
	s, err := CreateFormat8(root, "pw-backup")
	if err != nil {
		t.Fatal(err)
	}
	s.Close()
	store, _ := OpenStore(config.Config{LocalRoot: root})
	dest := t.TempDir()
	now := time.Date(2026, 12, 15, 10, 0, 0, 0, time.UTC)
	dir, err := BackUpVaultKey(store, "My/Vault", dest, now)
	if err != nil {
		t.Fatal(err)
	}
	if filepath.Base(dir) != "CryptoMako-My-Vault-key-backup-2026-12-15" {
		t.Fatalf("dir %s", dir)
	}
	for _, f := range KeyBackupFiles {
		a, _ := os.ReadFile(filepath.Join(root, f))
		b, err := os.ReadFile(filepath.Join(dir, f))
		if err != nil || string(a) != string(b) {
			t.Fatalf("%s not copied: %v", f, err)
		}
	}
	dir2, err := BackUpVaultKey(store, "My/Vault", dest, now)
	if err != nil || filepath.Base(dir2) != "CryptoMako-My-Vault-key-backup-2026-12-15 2" {
		t.Fatalf("second backup %s %v", dir2, err)
	}
	if _, err := BackUpVaultKey(newMemStore(), "x", dest, now); err == nil {
		t.Fatal("missing key files must fail")
	}
}

func TestPasswordProblem(t *testing.T) {
	if PasswordProblem("12345678", "12345678") != "" {
		t.Fatal("8 chars is enough")
	}
	if PasswordProblem("", "") == "" || PasswordProblem("1234567", "1234567") == "" {
		t.Fatal("empty / short must be refused")
	}
}

func isCreateKind(err error, k CreateErrorKind) bool {
	var ce *CreateError
	return errors.As(err, &ce) && ce.Kind == k
}
