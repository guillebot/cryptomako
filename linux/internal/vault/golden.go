package vault

import (
	"crypto/rand"
	"encoding/base64"
	"strings"
)

// Golden fixture tree, identical to the Swift VaultFixture (fixtures/README.md,
// fixtures/expected-ls.txt). CI regenerates it because fixtures/vault and
// fixtures/PASSWORD are gitignored.
var GoldenFixtureFiles = []struct {
	Path     string
	Contents []byte
}{
	{"/hello.txt", []byte("hello cryptomako\n")},
	{"/café résumé.txt", []byte("unicode filename check\n")},
	{"/" + strings.Repeat("n", 180) + ".txt", []byte("shortened-name check\n")},
	{"/notes/todo.md", []byte("buy milk\nwalk the dog\n")},
	{"/bin/tiny.png", []byte{
		0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
		0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
		0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
		0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
		0x42, 0x60, 0x82,
	}},
}

// CreateGoldenFixture writes a new format-8 vault at root holding the golden tree.
func CreateGoldenFixture(root, passphrase string) error {
	s, err := CreateFormat8(root, passphrase)
	if err != nil {
		return err
	}
	defer s.Close()
	for _, f := range GoldenFixtureFiles {
		if err := s.PutFile(f.Path, f.Contents); err != nil {
			return err
		}
	}
	return nil
}

// RandomFixturePassphrase returns 24 URL-safe random characters (test-only secret).
func RandomFixturePassphrase() (string, error) {
	b := make([]byte, 18)
	if _, err := rand.Read(b); err != nil {
		return "", err
	}
	s := base64.StdEncoding.EncodeToString(b)
	s = strings.NewReplacer("+", "A", "/", "B", "=", "").Replace(s)
	return s[:24], nil
}
