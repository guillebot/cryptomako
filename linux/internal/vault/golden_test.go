package vault

import (
	"bytes"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/binary"
	"encoding/json"
	"io"
	"os"
	"path/filepath"
	"testing"

	"github.com/guillebot/cryptomako/linux/internal/config"
)

func TestGoldenFixtureRoundtrip(t *testing.T) {
	root := filepath.Join(t.TempDir(), "vault")
	if err := CreateGoldenFixture(root, "golden-pass"); err != nil {
		t.Fatal(err)
	}
	s, err := Unlock(config.Config{LocalRoot: root, Passphrase: "golden-pass"})
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	for _, f := range GoldenFixtureFiles {
		r, err := s.Open(f.Path)
		if err != nil {
			t.Fatalf("%s: %v", f.Path, err)
		}
		got, _ := io.ReadAll(r)
		r.Close()
		if string(got) != string(f.Contents) {
			t.Fatalf("%s: contents differ", f.Path)
		}
	}
}

// versionMac must be HMAC over the big-endian version (Cryptomator spec), or
// macOS / Windows / Cryptomator refuse the vault.
func TestCreateFormat8VersionMacIsBigEndian(t *testing.T) {
	root := filepath.Join(t.TempDir(), "vault")
	s, err := CreateFormat8(root, "pw")
	if err != nil {
		t.Fatal(err)
	}
	s.Close()
	data, err := os.ReadFile(filepath.Join(root, "masterkey.cryptomator"))
	if err != nil {
		t.Fatal(err)
	}
	var f masterkeyFile
	if err := json.Unmarshal(data, &f); err != nil {
		t.Fatal(err)
	}
	unlocked, err := UnlockMasterkey(bytes.NewReader(data), "pw")
	if err != nil {
		t.Fatal(err)
	}
	var be [4]byte
	binary.BigEndian.PutUint32(be[:], uint32(f.Version))
	m := hmac.New(sha256.New, unlocked.MacKey)
	m.Write(be[:])
	if !hmac.Equal(m.Sum(nil), f.VersionMac) {
		t.Fatal("versionMac is not HMAC(macKey, BE uint32 version)")
	}
}
