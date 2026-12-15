package vault

import (
	"crypto/aes"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"os"
	"strings"

	aesWrap "github.com/NickBall/go-aes-key-wrap"
	"github.com/google/uuid"
	"github.com/guillebot/cryptomako/linux/internal/config"
	"golang.org/x/crypto/scrypt"
)

// CreateFormat8 writes a new empty format-8 SIV_GCM vault under root and returns
// an unlocked session. Used by CI / `cryptomako fixture` when golden fixtures
// are not present. Passphrase must be non-empty.
func CreateFormat8(root, passphrase string) (*Session, error) {
	if passphrase == "" {
		return nil, fmt.Errorf("vault: empty passphrase")
	}
	if err := os.MkdirAll(root, 0o755); err != nil {
		return nil, err
	}
	store, err := newLocalStore(root)
	if err != nil {
		return nil, err
	}
	return createInStore(store, config.Config{LocalRoot: root, Passphrase: passphrase}, passphrase, ScryptCostParam)
}

// createInStore writes masterkey.cryptomator, vault.cryptomator and the root
// directory's dirid.c9r through store, then proves the vault opens with the
// normal unlock path (same files as macOS / Windows / Cryptomator).
func createInStore(store objectStore, cfg config.Config, passphrase string, cost int) (*Session, error) {
	if passphrase == "" {
		return nil, fmt.Errorf("vault: empty passphrase")
	}
	encKey := make([]byte, masterKeySize)
	macKey := make([]byte, masterKeySize)
	defer wipe(encKey)
	defer wipe(macKey)
	if _, err := rand.Read(encKey); err != nil {
		return nil, err
	}
	if _, err := rand.Read(macKey); err != nil {
		return nil, err
	}
	salt := make([]byte, 8)
	if _, err := rand.Read(salt); err != nil {
		return nil, err
	}
	const blockSize = 8
	kek, err := scrypt.Key([]byte(passphrase), salt, cost, blockSize, 1, masterKeySize)
	if err != nil {
		return nil, err
	}
	defer wipe(kek)
	block, err := aes.NewCipher(kek)
	if err != nil {
		return nil, err
	}
	prim, err := aesWrap.Wrap(block, encKey)
	if err != nil {
		return nil, err
	}
	hmacWrapped, err := aesWrap.Wrap(block, macKey)
	if err != nil {
		return nil, err
	}
	mac := hmac.New(sha256.New, macKey)
	// Cryptomator: HMAC-SHA256(macKey, big-endian uint32 version). Hashing the
	// ASCII "999" made vaults that Cryptomator, macOS and Windows refuse.
	var versionBE [4]byte
	binary.BigEndian.PutUint32(versionBE[:], 999)
	mac.Write(versionBE[:])
	versionMac := mac.Sum(nil)

	mkJSON, err := json.Marshal(masterkeyFile{
		Version:          999,
		ScryptSalt:       salt,
		ScryptCostParam:  cost,
		ScryptBlockSize:  blockSize,
		PrimaryMasterKey: prim,
		HmacMasterKey:    hmacWrapped,
		VersionMac:       versionMac,
	})
	if err != nil {
		return nil, err
	}

	mk := Masterkey{EncKey: append([]byte(nil), encKey...), MacKey: append([]byte(nil), macKey...)}
	raw := mk.RawKey()
	token, err := signVaultJWT(raw, uuid.NewString())
	wipe(raw)
	if err != nil {
		return nil, err
	}

	cryptor := newCryptor(mk)
	rootPrefix, err := cryptor.dirPrefix("")
	if err != nil {
		cryptor.close()
		return nil, err
	}
	// Root dir id is "": dirid.c9r holds it encrypted like any file (Cryptomator 1.7+ backup).
	diridCipher, err := cryptor.EncryptContent(nil)
	cryptor.close() // Unlock re-opens keys from the files
	if err != nil {
		return nil, err
	}

	// masterkey first, vault.cryptomator last: a vault is only "there" once it can open.
	if err := store.Put("masterkey.cryptomator", mkJSON); err != nil {
		return nil, err
	}
	if err := store.Put(strings.TrimSuffix(rootPrefix, "/")+"/dirid.c9r", diridCipher); err != nil {
		return nil, err
	}
	if err := store.Put("vault.cryptomator", []byte(token)); err != nil {
		return nil, err
	}
	cfg.Passphrase = passphrase
	return unlockWithStore(cfg, store)
}

func signVaultJWT(rawKey []byte, jti string) (string, error) {
	headerJSON := []byte(`{"alg":"HS256","kid":"masterkeyfile:masterkey.cryptomator","typ":"JWT"}`)
	payload := vaultJWTPayload{
		Format:              Format8,
		ShorteningThreshold: defaultShorteningThreshold,
		CipherCombo:         "SIV_GCM",
		JTI:                 jti,
	}
	pb, err := json.Marshal(payload)
	if err != nil {
		return "", err
	}
	h := base64URLEncodeNoPad(headerJSON)
	p := base64URLEncodeNoPad(pb)
	signingInput := h + "." + p
	mac := hmac.New(sha256.New, rawKey)
	mac.Write([]byte(signingInput))
	sig := base64URLEncodeNoPad(mac.Sum(nil))
	return signingInput + "." + sig, nil
}
