package vault

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/jacobsa/crypto/siv"
)

func TestValidateNameRules(t *testing.T) {
	bad := []string{"", ".", "..", "a/b", "/", "a\x00b", "Icon\r", "tab\there", "del\x7f", "c1\u0085"}
	for _, n := range bad {
		if err := ValidateName(n); !errors.Is(err, ErrInvalidName) {
			t.Errorf("ValidateName(%q) = %v, want ErrInvalidName", n, err)
		}
	}
	good := []string{"hello.txt", "...", ".hidden", "a..b", "café résumé.txt", "back\\slash", "colon:name", "emoji 🦈"}
	for _, n := range good {
		if err := ValidateName(n); err != nil {
			t.Errorf("ValidateName(%q) = %v, want nil", n, err)
		}
	}
}

func TestScryptParamBounds(t *testing.T) {
	ok := [][2]int{{32768, 8}, {1 << 20, 16}, {2, 1}}
	for _, p := range ok {
		if err := CheckScryptParams(p[0], p[1]); err != nil {
			t.Errorf("CheckScryptParams(%d,%d) = %v", p[0], p[1], err)
		}
	}
	bad := [][2]int{{1 << 21, 8}, {32768, 17}, {0, 8}, {-32768, 8}, {30000, 8}, {32768, 0}, {1, 8}}
	for _, p := range bad {
		if err := CheckScryptParams(p[0], p[1]); !errors.Is(err, ErrUnsafeKeyDerivation) {
			t.Errorf("CheckScryptParams(%d,%d) = %v, want ErrUnsafeKeyDerivation", p[0], p[1], err)
		}
	}
}

func TestUnlockRefusesOversizedScrypt(t *testing.T) {
	for _, p := range [][2]int{{1 << 21, 8}, {1 << 15, 32}} {
		root := t.TempDir()
		if _, err := CreateFormat8(root, "pw-scrypt"); err != nil {
			t.Fatal(err)
		}
		mkPath := filepath.Join(root, "masterkey.cryptomator")
		raw, err := os.ReadFile(mkPath)
		if err != nil {
			t.Fatal(err)
		}
		var m map[string]any
		if err := json.Unmarshal(raw, &m); err != nil {
			t.Fatal(err)
		}
		m["scryptCostParam"] = p[0]
		m["scryptBlockSize"] = p[1]
		out, _ := json.Marshal(m)
		if err := os.WriteFile(mkPath, out, 0o600); err != nil {
			t.Fatal(err)
		}
		_, err = Unlock(config.Config{LocalRoot: root, Passphrase: "pw-scrypt"})
		if !errors.Is(err, ErrUnsafeKeyDerivation) {
			t.Fatalf("N=%d r=%d: got %v, want ErrUnsafeKeyDerivation", p[0], p[1], err)
		}
	}
}

func TestWritesRefuseInvalidNames(t *testing.T) {
	s, err := CreateFormat8(t.TempDir(), "pw-names")
	if err != nil {
		t.Fatal(err)
	}
	if err := s.PutFile("/..", []byte("x")); err == nil {
		t.Error("PutFile(\"/..\") succeeded")
	}
	for _, p := range []string{"/a\x00b", "/Icon\r", "/dir\x01/f.txt"} {
		if err := s.PutFile(p, []byte("x")); !errors.Is(err, ErrInvalidName) {
			t.Errorf("PutFile(%q) = %v, want ErrInvalidName", p, err)
		}
	}
}

// A vault-key holder can encrypt "..": listings must drop it.
func TestListingDropsForgedUnsafeNames(t *testing.T) {
	s, err := CreateFormat8(t.TempDir(), "pw-list")
	if err != nil {
		t.Fatal(err)
	}
	if err := s.PutFile("/hello.txt", []byte("hi")); err != nil {
		t.Fatal(err)
	}
	prefix, err := s.cryptor.dirPrefix("")
	if err != nil {
		t.Fatal(err)
	}
	objs, _, err := s.store.ListImmediate(prefix)
	if err != nil {
		t.Fatal(err)
	}
	var template []byte
	for _, k := range objs {
		if strings.HasSuffix(k, ".c9r") && !strings.HasSuffix(k, "dirid.c9r") {
			template, err = s.store.Get(k)
			if err != nil {
				t.Fatal(err)
			}
			break
		}
	}
	if template == nil {
		t.Fatal("no template file")
	}
	for _, bad := range []string{"..", ".", "evil\x01name", "Icon\r"} {
		enc, err := siv.Encrypt(nil, s.cryptor.mk.SivKey(), []byte(bad), [][]byte{[]byte("")})
		if err != nil {
			t.Fatal(err)
		}
		key := prefix + base64.URLEncoding.EncodeToString(enc) + ".c9r"
		if err := s.store.Put(key, template); err != nil {
			t.Fatal(err)
		}
	}
	entries, err := s.List("/", false)
	if err != nil {
		t.Fatal(err)
	}
	found := false
	for _, e := range entries {
		name := filepath.Base(e.Name)
		if ValidateName(name) != nil {
			t.Errorf("listed unsafe name %q", e.Name)
		}
		if name == "hello.txt" {
			found = true
		}
	}
	if !found {
		t.Fatalf("hello.txt missing from %v", entries)
	}
}
