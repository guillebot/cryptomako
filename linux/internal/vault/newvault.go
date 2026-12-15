package vault

import (
	"bytes"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"

	"github.com/google/uuid"
	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/s3"
)

// Store is the ciphertext object API a vault lives in (a directory or an S3 prefix).
type Store interface {
	objectStore
}

// ScryptCostParam is the scrypt N new vaults use (same as macOS / Windows / Cryptomator).
const ScryptCostParam = 1 << 15

// MinPasswordLength is enforced when creating a vault (same as macOS / Windows).
const MinPasswordLength = 8

// WriteCheckPrefix names the probe object Create New Vault writes and deletes first.
const WriteCheckPrefix = ".cryptomako-write-check-"

// OpenStore opens the object store cfg points at without unlocking anything
// (Create New Vault, Back Up Vault Key, probes).
func OpenStore(cfg config.Config) (Store, error) {
	if cfg.IsLocal() {
		return newLocalStore(cfg.LocalRoot)
	}
	client, err := s3.New(s3.Settings{
		Endpoint:  cfg.Endpoint,
		Region:    cfg.Region,
		Bucket:    cfg.Bucket,
		AccessKey: cfg.AccessKey,
		SecretKey: cfg.SecretKey,
		PathStyle: cfg.PathStyle,
	})
	if err != nil {
		return nil, err
	}
	// AppPreferences proxyMode → HTTP(S) transport (system/direct/custom).
	client.SetHTTPClient(config.NewHTTPClient(config.LoadAppPreferences("")))
	return newS3StoreFrom(client, cfg.Prefix), nil
}

// UnlockStore unlocks the vault in an already opened store.
func UnlockStore(cfg config.Config, store Store) (*Session, error) {
	if cfg.Passphrase == "" {
		return nil, fmt.Errorf("vault: missing passphrase")
	}
	return unlockWithStore(cfg, store)
}

// ProbeResult says what is at a vault location.
type ProbeResult int

const (
	ProbeEmpty ProbeResult = iota
	ProbeExistingVault
	ProbePartialVault
)

func (p ProbeResult) String() string {
	switch p {
	case ProbeExistingVault:
		return "existing vault"
	case ProbePartialVault:
		return "partial vault"
	}
	return "empty"
}

// ProbeVault reports whether the location is empty, holds a vault, or only part of one.
// It also returns the vault files it found.
func ProbeVault(store Store) (ProbeResult, []string, error) {
	var found []string
	objects, prefixes, err := store.ListImmediate("")
	if err != nil {
		return ProbeEmpty, nil, err
	}
	have := map[string]bool{}
	for _, o := range objects {
		have[o] = true
	}
	for _, name := range []string{"vault.cryptomator", "masterkey.cryptomator"} {
		if have[name] {
			found = append(found, name)
		}
	}
	for _, p := range prefixes {
		if p == "d/" {
			found = append(found, "d/")
		}
	}
	switch {
	case have["vault.cryptomator"]:
		return ProbeExistingVault, found, nil
	case len(found) > 0:
		return ProbePartialVault, found, nil
	}
	return ProbeEmpty, nil, nil
}

// CreateErrorKind classifies why Create New Vault refused or failed.
type CreateErrorKind int

const (
	CreateNotEmpty CreateErrorKind = iota
	CreateWeakPassword
	CreateNotWritable
	CreateNotDeletable
	CreateVerifyFailed
)

// CreateError is a Create New Vault refusal. Leftover names an object the write
// check could not remove (never deleted by anything else).
type CreateError struct {
	Kind     CreateErrorKind
	Msg      string
	Leftover string
	Err      error
}

func (e *CreateError) Error() string { return e.Msg }
func (e *CreateError) Unwrap() error { return e.Err }

// PasswordProblem returns why a new vault password is refused, or "".
func PasswordProblem(password, confirm string) string {
	switch {
	case password == "":
		return "Enter a password."
	case len([]rune(password)) < MinPasswordLength:
		return fmt.Sprintf("Use at least %d characters.", MinPasswordLength)
	case password != confirm:
		return "The passwords don't match."
	}
	return ""
}

// CheckWriteAccess writes and deletes a small probe object so a key that can
// read but not write (or not delete) is caught before any vault file exists.
func CheckWriteAccess(store Store, bucket string) error {
	key := WriteCheckPrefix + uuid.NewString()
	if err := store.Put(key, []byte("CryptoMako write check. Safe to delete.\n")); err != nil {
		return &CreateError{Kind: CreateNotWritable, Msg: "Can't write to this location: " + s3.Explain(err, bucket), Err: err}
	}
	if err := store.Delete(key); err != nil {
		return &CreateError{Kind: CreateNotDeletable, Leftover: key,
			Msg: "Wrote a test file but couldn't delete it (" + key + "): " + s3.Explain(err, bucket) +
				" Delete it by hand; no vault was created.", Err: err}
	}
	return nil
}

// CreateVault creates a new format-8 vault in an empty store: password check,
// emptiness check, write check, then the vault files, then a normal unlock to verify.
func CreateVault(store Store, cfg config.Config, password, confirm, bucket string) (*Session, error) {
	return createVaultWithCost(store, cfg, password, confirm, bucket, ScryptCostParam)
}

func createVaultWithCost(store Store, cfg config.Config, password, confirm, bucket string, cost int) (*Session, error) {
	if p := PasswordProblem(password, confirm); p != "" {
		return nil, &CreateError{Kind: CreateWeakPassword, Msg: p}
	}
	probe, found, err := ProbeVault(store)
	if err != nil {
		return nil, fmt.Errorf("can't look at this location: %s", s3.Explain(err, bucket))
	}
	if probe != ProbeEmpty {
		return nil, &CreateError{Kind: CreateNotEmpty,
			Msg: fmt.Sprintf("Vault files already exist at this location (%s). Nothing was changed.", strings.Join(found, ", "))}
	}
	if err := CheckWriteAccess(store, bucket); err != nil {
		return nil, err
	}
	s, err := createInStore(store, cfg, password, cost)
	if err != nil {
		var ce *CreateError
		if errors.As(err, &ce) {
			return nil, err
		}
		return nil, &CreateError{Kind: CreateVerifyFailed, Msg: "Creating the vault failed: " + s3.Explain(err, bucket), Err: err}
	}
	return s, nil
}

// KeyBackupFiles are the two files a vault key backup holds (both stay encrypted
// with the vault password).
var KeyBackupFiles = []string{"masterkey.cryptomator", "vault.cryptomator"}

// BackUpVaultKey copies masterkey.cryptomator and vault.cryptomator into a new
// folder "CryptoMako-<vault>-key-backup-<yyyy-MM-dd>" (" 2", " 3"… if taken) under
// destParent, reads them back to verify, and returns the folder. Works while locked.
func BackUpVaultKey(store Store, vaultName, destParent string, now time.Time) (string, error) {
	files := make(map[string][]byte, len(KeyBackupFiles))
	for _, name := range KeyBackupFiles {
		data, err := store.Get(name)
		if err != nil {
			return "", fmt.Errorf("read %s: %w", name, err)
		}
		files[name] = data
	}
	safe := strings.Map(func(r rune) rune {
		if r == '/' || r == '\\' || r == ':' || r < 32 {
			return '-'
		}
		return r
	}, vaultName)
	base := fmt.Sprintf("CryptoMako-%s-key-backup-%s", safe, now.Format("2006-01-02"))
	if err := os.MkdirAll(destParent, 0o700); err != nil {
		return "", err
	}
	dir := filepath.Join(destParent, base)
	for i := 2; ; i++ {
		err := os.Mkdir(dir, 0o700)
		if err == nil {
			break
		}
		if !os.IsExist(err) {
			return "", err
		}
		dir = filepath.Join(destParent, fmt.Sprintf("%s %d", base, i))
	}
	fail := func(err error) (string, error) {
		_ = os.RemoveAll(dir)
		return "", err
	}
	for _, name := range KeyBackupFiles {
		p := filepath.Join(dir, name)
		if err := os.WriteFile(p, files[name], 0o600); err != nil {
			return fail(err)
		}
		back, err := os.ReadFile(p)
		if err != nil {
			return fail(err)
		}
		if !bytes.Equal(back, files[name]) {
			return fail(fmt.Errorf("verify %s: the copy differs from the vault", name))
		}
	}
	return dir, nil
}
