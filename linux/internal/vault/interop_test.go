package vault

import (
	"bytes"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/guillebot/cryptomako/linux/internal/config"
)

// Vaults written by the other platforms (fixtures/interop) must open here.
func TestInteropFixtureVaultsOpen(t *testing.T) {
	for _, platform := range []string{"linux", "macos", "ios-vault", "unpadded-names"} {
		t.Run(platform, func(t *testing.T) {
			dir := filepath.Join("..", "..", "..", "fixtures", "interop", platform)
			pass, err := os.ReadFile(filepath.Join(dir, "PASSWORD.txt"))
			if err != nil {
				t.Fatalf("missing fixture: %v", err)
			}
			root, _ := filepath.Abs(filepath.Join(dir, "vault"))
			s, err := Unlock(config.Config{LocalRoot: root, Passphrase: strings.TrimSpace(string(pass))})
			if err != nil {
				t.Fatalf("unlock %s vault: %v", platform, err)
			}
			defer s.Close()
			for _, f := range GoldenFixtureFiles {
				r, err := s.Open(f.Path)
				if err != nil {
					t.Fatalf("open %s: %v", f.Path, err)
				}
				got, err := io.ReadAll(r)
				r.Close()
				if err != nil || !bytes.Equal(got, f.Contents) {
					t.Fatalf("%s: got %q err %v", f.Path, got, err)
				}
			}
			entries, err := s.List("/", true)
			if err != nil {
				t.Fatal(err)
			}
			files := 0
			for _, e := range entries {
				if !e.IsDir {
					files++
				}
			}
			if files != len(GoldenFixtureFiles) {
				t.Fatalf("%d files in the %s vault, want %d", files, platform, len(GoldenFixtureFiles))
			}
		})
	}
}
