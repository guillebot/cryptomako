package vault

import (
	"errors"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
)

// 1.2.8: conflict copies, server-side rename copies, padded .c9s, dirid.c9r.

func TestConflictNameFormat(t *testing.T) {
	at := time.Date(2026, 12, 15, 20, 30, 0, 0, time.FixedZone("ART", -3*3600))
	cases := []struct {
		name, device string
		n            int
		want         string
	}{
		{"report.pdf", "Guille's Mac/Studio: 2", 1, "report (Conflict from Guille's MacStudio 2 2026-12-15 2030).pdf"},
		{"archive.tar.gz", "pc", 1, "archive.tar (Conflict from pc 2026-12-15 2030).gz"},
		{".bashrc", "pc", 1, ".bashrc (Conflict from pc 2026-12-15 2030)"},
		{"README", "pc", 3, "README (Conflict from pc 2026-12-15 2030 3)"},
	}
	for _, c := range cases {
		if got := ConflictName(c.name, c.device, at, c.n); got != c.want {
			t.Errorf("ConflictName(%q) = %q, want %q", c.name, got, c.want)
		}
	}
	if NumberedName("a.txt", 2) != "a 2.txt" {
		t.Error(NumberedName("a.txt", 2))
	}
}

func checkConflicts(t *testing.T, s *Session) {
	t.Helper()
	tag, err := s.PutFileIf("/doc.txt", []byte("v1"), PutCondition{IfNoneMatch: true})
	if err != nil || tag == "" {
		t.Fatalf("create: %q %v", tag, err)
	}
	if _, err := s.PutFileIf("/doc.txt", []byte("dup"), PutCondition{IfNoneMatch: true}); !errors.Is(err, ErrConflict) {
		t.Fatalf("new file over an existing one: %v", err)
	}
	// Another device writes v2; our edit of v1 must not overwrite it.
	if err := s.PutFile("/doc.txt", []byte("theirs")); err != nil {
		t.Fatal(err)
	}
	if _, err := s.PutFileIf("/doc.txt", []byte("ours"), PutCondition{IfMatch: tag}); !errors.Is(err, ErrConflict) {
		t.Fatalf("stale If-Match: %v", err)
	}
	at := time.Date(2026, 12, 15, 20, 30, 0, 0, time.Local)
	cp, _, err := s.SaveConflictCopy("/doc.txt", []byte("ours"), "dev:1", at)
	if err != nil {
		t.Fatal(err)
	}
	if cp != "/doc (Conflict from dev1 2026-12-15 2030).txt" {
		t.Fatalf("copy path %q", cp)
	}
	cp2, _, err := s.SaveConflictCopy("/doc.txt", []byte("ours again"), "dev:1", at)
	if err != nil || cp2 != "/doc (Conflict from dev1 2026-12-15 2030 2).txt" {
		t.Fatalf("second copy %q %v", cp2, err)
	}
	if got := readAll(t, s, "/doc.txt"); got != "theirs" {
		t.Fatalf("server copy changed: %q", got)
	}
	if got := readAll(t, s, cp); got != "ours" {
		t.Fatalf("conflict copy %q", got)
	}
	// Fresh read → If-Match succeeds.
	_, cur, err := s.ReadFileETag("/doc.txt")
	if err != nil {
		t.Fatal(err)
	}
	if _, err := s.PutFileIf("/doc.txt", []byte("next"), PutCondition{IfMatch: cur}); err != nil {
		t.Fatalf("current If-Match: %v", err)
	}
}

func TestConflictsOnLocalStore(t *testing.T) {
	_, unlock := unpaddedVault(t)
	checkConflicts(t, unlock())
}

func TestConflictsOnS3(t *testing.T) {
	srv, store, cfg := fakeS3Store(t, "c/")
	s, err := CreateVault(store, cfg, fakePassword, fakePassword, "vault")
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	checkConflicts(t, s)
	if srv.Requests("PUT") == 0 {
		t.Fatal("no PUTs")
	}
}

func TestConflictsWhenProviderRejectsConditionalHeaders(t *testing.T) {
	srv, store, cfg := fakeS3Store(t, "r/")
	s, err := CreateVault(store, cfg, fakePassword, fakePassword, "vault")
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	srv.RejectConditional = true
	checkConflicts(t, s)
	if !store.noConditional.Load() {
		t.Fatal("fallback flag not set")
	}
}

func TestRenameUsesServerSideCopy(t *testing.T) {
	srv, store, cfg := fakeS3Store(t, "m/")
	s, err := CreateVault(store, cfg, fakePassword, fakePassword, "vault")
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	if err := s.PutFile("/a.txt", []byte("payload")); err != nil {
		t.Fatal(err)
	}
	// Any object download during the move fails it: the copy must be server-side.
	srv.SetFail(func(r *http.Request) (int, string) {
		if r.Method == http.MethodGet && r.URL.Query().Get("list-type") == "" {
			return 500, "<Error><Code>InternalError</Code><Message>no downloads</Message></Error>"
		}
		return 0, ""
	})
	if err := s.Rename("/a.txt", "/b.txt"); err != nil {
		t.Fatal(err)
	}
	srv.SetFail(nil)
	if got := readAll(t, s, "/b.txt"); got != "payload" {
		t.Fatalf("%q", got)
	}
	if exists := store.Exists("a.txt"); exists {
		t.Fatal("unexpected")
	}
	srv.NoCopy = true
	if err := s.Rename("/b.txt", "/c.txt"); err != nil {
		t.Fatalf("fallback get+put: %v", err)
	}
	if got := readAll(t, s, "/c.txt"); got != "payload" {
		t.Fatalf("%q", got)
	}
}

func TestNewFoldersWriteEncryptedDirIDBackup(t *testing.T) {
	root, unlock := unpaddedVault(t)
	s := unlock()
	if err := s.EnsureDir("/fresh"); err != nil {
		t.Fatal(err)
	}
	n := nodeNamed(t, s, "/fresh")
	prefix, err := s.cryptor.dirPrefix(n.dirID)
	if err != nil {
		t.Fatal(err)
	}
	data, err := os.ReadFile(filepath.Join(root, prefix+"dirid.c9r"))
	if err != nil {
		t.Fatal(err)
	}
	if len(data) != 132 {
		t.Fatalf("dirid.c9r is %d bytes, want 132 like Cryptomator", len(data))
	}
	if id, ok := s.ReadDirIDBackup(data); !ok || id != n.dirID {
		t.Fatalf("decrypted %q %v", id, ok)
	}
	marker, _ := os.ReadFile(filepath.Join(root, n.ciphertextKey))
	if string(marker) != n.dirID {
		t.Fatal("dir.c9r must stay plain text")
	}
}

func TestDirIDBackupReaderAcceptsEveryForm(t *testing.T) {
	_, unlock := unpaddedVault(t)
	s := unlock()
	if id, ok := s.ReadDirIDBackup(nil); !ok || id != "" {
		t.Fatal("empty")
	}
	if id, ok := s.ReadDirIDBackup([]byte("0d7163d6-edb7-4b3b-be69-1f4996ddb3bc")); !ok || id != "0d7163d6-edb7-4b3b-be69-1f4996ddb3bc" {
		t.Fatal("plaintext")
	}
	if _, ok := s.ReadDirIDBackup(make([]byte, 100)); ok {
		t.Fatal("garbage accepted")
	}
}

// dirid.c9r written by stock Cryptomator (root 96 bytes, subfolders 132) and by
// iOS since cryptomako-ios PR #8 (root 68 bytes header-only, subfolders 132).
func TestForeignDirIDBackupsDecrypt(t *testing.T) {
	for _, c := range []struct {
		fixture string
		root    int
		folders int
	}{{"cryptomator", 96, 4}, {"ios-vault", 68, 3}} {
		t.Run(c.fixture, func(t *testing.T) {
			dir := filepath.Join("..", "..", "..", "fixtures", "interop", c.fixture)
			pass, _ := os.ReadFile(filepath.Join(dir, "PASSWORD.txt"))
			root, _ := filepath.Abs(filepath.Join(dir, "vault"))
			s, err := Unlock(config.Config{LocalRoot: root, Passphrase: strings.TrimSpace(string(pass))})
			if err != nil {
				t.Fatal(err)
			}
			defer s.Close()
			ids := []string{""}
			for i := 0; i < len(ids); i++ {
				nodes, err := s.listDir(ids[i])
				if err != nil {
					t.Fatal(err)
				}
				for _, n := range nodes {
					if n.kind == nodeDir {
						ids = append(ids, n.dirID)
					}
				}
			}
			if len(ids) != c.folders {
				t.Fatalf("%d folders", len(ids))
			}
			for _, id := range ids {
				prefix, _ := s.cryptor.dirPrefix(id)
				data, err := os.ReadFile(filepath.Join(root, prefix+"dirid.c9r"))
				if err != nil {
					t.Fatal(err)
				}
				want := 132
				if id == "" {
					want = c.root
				}
				if len(data) != want {
					t.Fatalf("%q: %d bytes, want %d", id, len(data), want)
				}
				if got, ok := s.ReadDirIDBackup(data); !ok || got != id {
					t.Fatalf("%q decrypted as %q %v", id, got, ok)
				}
			}
		})
	}
}

func longFolderNode(t *testing.T, s *Session) node {
	t.Helper()
	for _, f := range GoldenFixtureFiles {
		if len(f.Path) > 150 {
			return nodeNamed(t, s, f.Path)
		}
	}
	t.Fatal("no long name in the golden tree")
	return node{}
}

func TestRenameRewritesUnpaddedC9sPadded(t *testing.T) {
	root, unlock := unpaddedVault(t)
	long := longFolderNode(t, unlock())
	folder := strings.TrimSuffix(long.ciphertextKey, "contents.c9r")
	hash := strings.TrimSuffix(strings.TrimSuffix(folder, "/")[strings.LastIndex(strings.TrimSuffix(folder, "/"), "/")+1:], ".c9s")
	parent := strings.TrimSuffix(folder, hash+".c9s/")
	unpadded := parent + strings.TrimRight(hash, "=") + ".c9s/"
	if err := os.Rename(filepath.Join(root, folder), filepath.Join(root, unpadded)); err != nil {
		t.Fatal(err)
	}
	s := unlock()
	p := "/" + long.clearName
	if err := s.Rename(p, p+"2"); err != nil {
		t.Fatal(err)
	}
	n := nodeNamed(t, s, p+"2")
	if !strings.HasSuffix(n.cipherName, "=.c9s") {
		t.Fatalf("not padded: %s", n.cipherName)
	}
	if exists(root, unpadded+"contents.c9r") || exists(root, unpadded+"name.c9s") {
		t.Fatal("old .c9s folder left behind")
	}
	if got := readAll(t, s, p+"2"); got == "" {
		t.Fatal("content lost")
	}
}

func TestDeletingAFolderRemovesItsOtherSpelling(t *testing.T) {
	root, unlock := unpaddedVault(t)
	s0 := unlock()
	var dir node
	for i := 0; i < 12 && dir.dirID == ""; i++ {
		p := "/" + strings.Repeat("p", i+1)
		if err := s0.EnsureDir(p); err != nil {
			t.Fatal(err)
		}
		if n := nodeNamed(t, s0, p); strings.Contains(n.cipherName, "=") {
			dir = n
		}
	}
	if dir.dirID == "" {
		t.Fatal("no padded folder name in 12 tries")
	}
	folder := strings.TrimSuffix(dir.ciphertextKey, "dir.c9r")
	twin := strings.TrimSuffix(twinKey(strings.TrimSuffix(folder, "/")), "") + "/"
	if err := os.MkdirAll(filepath.Join(root, twin), 0o755); err != nil {
		t.Fatal(err)
	}
	data, _ := os.ReadFile(filepath.Join(root, dir.ciphertextKey))
	if err := os.WriteFile(filepath.Join(root, twin+"dir.c9r"), data, 0o600); err != nil {
		t.Fatal(err)
	}
	s := unlock()
	entries, _ := s.List("/", false)
	seen := 0
	for _, e := range entries {
		if e.Name == "/"+dir.clearName {
			seen++
		}
	}
	if seen != 1 {
		t.Fatalf("listed %d times", seen)
	}
	if err := s.DeletePath("/" + dir.clearName); err != nil {
		t.Fatal(err)
	}
	if exists(root, dir.ciphertextKey) || exists(root, twin+"dir.c9r") {
		t.Fatal("a spelling survived the delete")
	}
}

func TestDeletingALongNameRemovesItsOtherSpelling(t *testing.T) {
	root, unlock := unpaddedVault(t)
	long := longFolderNode(t, unlock())
	folder := strings.TrimSuffix(long.ciphertextKey, "contents.c9r")
	hash := strings.TrimSuffix(strings.TrimSuffix(folder, "/")[strings.LastIndex(strings.TrimSuffix(folder, "/"), "/")+1:], ".c9s")
	parent := strings.TrimSuffix(folder, hash+".c9s/")
	twin := parent + strings.TrimRight(hash, "=") + ".c9s/"
	if err := os.MkdirAll(filepath.Join(root, twin), 0o755); err != nil {
		t.Fatal(err)
	}
	for _, f := range []string{"contents.c9r", "name.c9s"} {
		b, _ := os.ReadFile(filepath.Join(root, folder+f))
		if err := os.WriteFile(filepath.Join(root, twin+f), b, 0o600); err != nil {
			t.Fatal(err)
		}
	}
	s := unlock()
	if err := s.DeleteFile("/" + long.clearName); err != nil {
		t.Fatal(err)
	}
	for _, k := range []string{folder + "contents.c9r", twin + "contents.c9r", twin + "name.c9s"} {
		if exists(root, k) {
			t.Fatalf("%s survived", k)
		}
	}
}
