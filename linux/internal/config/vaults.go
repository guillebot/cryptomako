package config

import (
	"crypto/rand"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
	"unicode"

	"golang.org/x/text/unicode/norm"
)

// Vault profiles (same JSON model as the macOS app's vaults.json /
// VaultProfilesStore): ~/.config/cryptomako/vaults.json. Secrets never go in
// it; per vault they come from CRYPTOMAKO_PASSWORD_<NAME> /
// CRYPTOMAKO_SECRET_KEY_<NAME>, falling back to the unsuffixed variables.

// VaultSettings mirrors macOS VaultSettings (non-secret).
type VaultSettings struct {
	StorageMode    string `json:"storageMode"`
	Endpoint       string `json:"endpoint"`
	Region         string `json:"region"`
	Bucket         string `json:"bucket"`
	Prefix         string `json:"prefix"`
	AccessKey      string `json:"accessKey"`
	LocalVaultPath string `json:"localVaultPath,omitempty"`
	AutoReconnect  bool   `json:"autoReconnect"`

	extra extraKeys // keys this build does not know; written back on save
}

// IsLocal reports a vault directory on disk.
func (s VaultSettings) IsLocal() bool { return s.StorageMode == "local" }

func (s VaultSettings) hasAnyValue() bool {
	return s.Endpoint != "" || s.Bucket != "" || s.AccessKey != "" || s.LocalVaultPath != "" || s.Prefix != ""
}

// VaultProfile is one vault.
type VaultProfile struct {
	ID                string        `json:"id"`
	Name              string        `json:"name"`
	Settings          VaultSettings `json:"settings"`
	DomainIdentifier  *string       `json:"domainIdentifier,omitempty"`
	UsesLegacyStorage bool          `json:"usesLegacyStorage"`
	AddedAt           time.Time     `json:"addedAt"`
	// RemoveFromMacWhenLocked is the shared vaults.json key (macOS name) for
	// "remove from this computer when locked": on unmount, wait for uploads,
	// then wipe local copies. Off by default.
	RemoveFromMacWhenLocked bool `json:"removeFromMacWhenLocked"`

	extra extraKeys
}

// VaultProfiles is the vaults.json file.
type VaultProfiles struct {
	Version           int            `json:"version"`
	Profiles          []VaultProfile `json:"profiles"`
	SyncVolumeVaultID *string        `json:"syncVolumeVaultID,omitempty"`
	DefaultVaultID    *string        `json:"defaultVaultID,omitempty"`

	extra extraKeys
}

// LegacyVaultName is what the migrated single vault is called (same as macOS).
const LegacyVaultName = "CryptoMako"

// MaxVaultNameLength is shared with macOS / Windows.
const MaxVaultNameLength = 40

// DefaultVaultsPath returns ~/.config/cryptomako/vaults.json (XDG).
func DefaultVaultsPath() string {
	return filepath.Join(filepath.Dir(DefaultConfigPath()), "vaults.json")
}

// LoadOrMigrateVaults loads vaults.json, or creates it with the single-vault
// config.json as vault #1 ("CryptoMako", settings read live from config.json).
// Idempotent; never modifies config.json; an unreadable vaults.json is moved
// aside, never overwritten in place.
func LoadOrMigrateVaults(storePath, legacyConfigPath string) (*VaultProfiles, error) {
	if data, err := os.ReadFile(storePath); err == nil {
		var p VaultProfiles
		if jerr := json.Unmarshal(data, &p); jerr != nil {
			// Never drop or replace vaults silently: leave the file alone and say why.
			return nil, fmt.Errorf("can't read the vault list %s: %v. Nothing was changed. Fix the file (or move it away to start over) and try again", storePath, jerr)
		}
		p.applyDefaults()
		return &p, nil
	} else if !os.IsNotExist(err) {
		return nil, err
	}
	store := &VaultProfiles{Version: 1, Profiles: []VaultProfile{}}
	if legacy, ok := legacySettings(legacyConfigPath); ok {
		store.Profiles = append(store.Profiles, VaultProfile{
			ID:                newID(),
			Name:              LegacyVaultName,
			Settings:          legacy,
			UsesLegacyStorage: true,
			AddedAt:           time.Now().UTC().Truncate(time.Second),
		})
	}
	if err := store.Save(storePath); err != nil {
		return nil, err
	}
	return store, nil
}

// applyDefaults fills keys an older or other-platform vaults.json may omit.
func (v *VaultProfiles) applyDefaults() {
	if v.Version == 0 {
		v.Version = 1
	}
	if v.Profiles == nil {
		v.Profiles = []VaultProfile{}
	}
	for i := range v.Profiles {
		p := &v.Profiles[i]
		if p.ID == "" {
			p.ID = newID()
		}
		if p.Settings.StorageMode == "" {
			if p.Settings.LocalVaultPath != "" {
				p.Settings.StorageMode = "local"
			} else {
				p.Settings.StorageMode = "s3"
			}
		}
		if p.Settings.Region == "" && !p.Settings.IsLocal() {
			p.Settings.Region = "us-east-1"
		}
	}
}

func legacySettings(path string) (VaultSettings, bool) {
	f, err := loadFile(path)
	if err != nil {
		return VaultSettings{}, false
	}
	s := VaultSettings{
		StorageMode: "s3",
		Endpoint:    f.Endpoint,
		Region:      firstNonEmpty(f.Region, "us-east-1"),
		Bucket:      f.Bucket,
		Prefix:      f.Prefix,
		AccessKey:   firstNonEmpty(f.AccessKey, f.AccessKeyID),
	}
	return s, s.hasAnyValue()
}

// SettingsFor returns the settings to connect with; vault #1 follows config.json live.
func SettingsFor(p VaultProfile, legacyConfigPath string) VaultSettings {
	if p.UsesLegacyStorage {
		if s, ok := legacySettings(legacyConfigPath); ok {
			return s
		}
	}
	return p.Settings
}

// Save writes atomically (0600).
func (v *VaultProfiles) Save(path string) error {
	if err := os.MkdirAll(filepath.Dir(path), 0o700); err != nil {
		return err
	}
	data, err := json.MarshalIndent(v, "", "  ")
	if err != nil {
		return err
	}
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, data, 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

// NormalizeVaultName trims and NFC-normalizes.
func NormalizeVaultName(raw string) string {
	return norm.NFC.String(strings.TrimSpace(raw))
}

// VaultFolderKey compares names like Finder folders: spaces removed, case-insensitive.
func VaultFolderKey(name string) string {
	return strings.ToLower(strings.ReplaceAll(NormalizeVaultName(name), " ", ""))
}

func vaultNameCharAllowed(r rune) bool {
	switch r {
	case ' ', '-', '_', '.', '(', ')':
		return true
	}
	return (unicode.IsLetter(r) || unicode.IsDigit(r)) && !unicode.IsControl(r)
}

// VaultNameProblem returns "" when valid. others are the names of every other vault.
func VaultNameProblem(raw string, others []string) string {
	name := NormalizeVaultName(raw)
	if name == "" || strings.ReplaceAll(name, ".", "") == "" {
		return "Enter a name."
	}
	if len([]rune(name)) > MaxVaultNameLength {
		return fmt.Sprintf("Use at most %d characters.", MaxVaultNameLength)
	}
	if strings.HasPrefix(name, ".") {
		return "The name can't start with a dot."
	}
	for _, r := range name {
		if !vaultNameCharAllowed(r) {
			return fmt.Sprintf("The name can't contain %q. Use letters, numbers, spaces, - _ . ( ).", r)
		}
	}
	key := VaultFolderKey(name)
	for _, o := range others {
		if VaultFolderKey(o) == key {
			return fmt.Sprintf("%q already uses this name.", o)
		}
	}
	return ""
}

// SuggestVaultName defaults to the bucket (plus the last prefix folder), valid and unique.
func SuggestVaultName(s VaultSettings, others []string) string {
	var base string
	if s.IsLocal() {
		base = filepath.Base(s.LocalVaultPath)
	} else {
		base = s.Bucket
		parts := strings.Split(strings.Trim(s.Prefix, "/"), "/")
		if last := parts[len(parts)-1]; last != "" {
			if base == "" {
				base = last
			} else {
				base += "-" + last
			}
		}
	}
	var b strings.Builder
	for _, r := range NormalizeVaultName(base) {
		if vaultNameCharAllowed(r) {
			b.WriteRune(r)
		} else {
			b.WriteRune('-')
		}
	}
	name := strings.TrimLeft(b.String(), ".")
	if r := []rune(name); len(r) > MaxVaultNameLength {
		name = string(r[:MaxVaultNameLength])
	}
	name = strings.TrimSpace(name)
	if name == "" {
		name = "Vault"
	}
	return uniquifyVaultName(name, others)
}

func uniquifyVaultName(name string, others []string) string {
	keys := map[string]bool{}
	for _, o := range others {
		keys[VaultFolderKey(o)] = true
	}
	if !keys[VaultFolderKey(name)] {
		return name
	}
	for n := 2; ; n++ {
		suffix := fmt.Sprintf(" %d", n)
		r := []rune(name)
		if max := MaxVaultNameLength - len(suffix); len(r) > max {
			r = r[:max]
		}
		cand := string(r) + suffix
		if !keys[VaultFolderKey(cand)] {
			return cand
		}
	}
}

func (v *VaultProfiles) names(except string) []string {
	var out []string
	for _, p := range v.Profiles {
		if p.ID != except {
			out = append(out, p.Name)
		}
	}
	return out
}

// Find by id, or by name (case- and space-insensitive).
func (v *VaultProfiles) Find(query string) (*VaultProfile, error) {
	for i := range v.Profiles {
		if v.Profiles[i].ID == query {
			return &v.Profiles[i], nil
		}
	}
	key := VaultFolderKey(query)
	var hit *VaultProfile
	for i := range v.Profiles {
		if VaultFolderKey(v.Profiles[i].Name) == key {
			if hit != nil {
				return nil, fmt.Errorf("%q matches more than one vault; use its id", query)
			}
			hit = &v.Profiles[i]
		}
	}
	if hit == nil {
		return nil, fmt.Errorf("no vault named %q (see: cryptomako vaults list)", query)
	}
	return hit, nil
}

// Default returns the chosen default, else vault #1, else the first (nil = none).
func (v *VaultProfiles) Default() *VaultProfile {
	if v.DefaultVaultID != nil {
		if p, err := v.Find(*v.DefaultVaultID); err == nil {
			return p
		}
	}
	for i := range v.Profiles {
		if v.Profiles[i].UsesLegacyStorage {
			return &v.Profiles[i]
		}
	}
	if len(v.Profiles) > 0 {
		return &v.Profiles[0]
	}
	return nil
}

// Add a profile; empty name defaults to the bucket.
func (v *VaultProfiles) Add(name string, s VaultSettings) (*VaultProfile, error) {
	if !s.IsLocal() {
		if err := ValidateEndpoint(s.Endpoint); err != nil {
			return nil, err
		}
	}
	others := v.names("")
	if strings.TrimSpace(name) == "" {
		name = SuggestVaultName(s, others)
	}
	name = NormalizeVaultName(name)
	if p := VaultNameProblem(name, others); p != "" {
		return nil, fmt.Errorf("%s", p)
	}
	if s.StorageMode == "" {
		s.StorageMode = "s3"
	}
	if s.Region == "" && !s.IsLocal() {
		s.Region = "us-east-1"
	}
	s.Prefix = normalizePrefix(s.Prefix)
	v.Profiles = append(v.Profiles, VaultProfile{ID: newID(), Name: name, Settings: s, AddedAt: time.Now().UTC().Truncate(time.Second)})
	return &v.Profiles[len(v.Profiles)-1], nil
}

// Remove forgets a profile (the bucket is never touched).
func (v *VaultProfiles) Remove(query string) (VaultProfile, error) {
	p, err := v.Find(query)
	if err != nil {
		return VaultProfile{}, err
	}
	removed := *p
	out := v.Profiles[:0]
	for _, q := range v.Profiles {
		if q.ID != removed.ID {
			out = append(out, q)
		}
	}
	v.Profiles = out
	if v.DefaultVaultID != nil && *v.DefaultVaultID == removed.ID {
		v.DefaultVaultID = nil
	}
	return removed, nil
}

// Rename applies the naming rules.
func (v *VaultProfiles) Rename(query, newName string) error {
	p, err := v.Find(query)
	if err != nil {
		return err
	}
	newName = NormalizeVaultName(newName)
	if prob := VaultNameProblem(newName, v.names(p.ID)); prob != "" {
		return fmt.Errorf("%s", prob)
	}
	p.Name = newName
	return nil
}

// Use chooses the default vault.
func (v *VaultProfiles) Use(query string) error {
	p, err := v.Find(query)
	if err != nil {
		return err
	}
	id := p.ID
	v.DefaultVaultID = &id
	return nil
}

// VaultEnvName is base + "_" + upper-cased name with non-alphanumerics as "_".
func VaultEnvName(base string, p VaultProfile) string {
	var b strings.Builder
	for _, r := range strings.ToUpper(NormalizeVaultName(p.Name)) {
		if r < 128 && (unicode.IsLetter(r) || unicode.IsDigit(r)) {
			b.WriteRune(r)
		} else {
			b.WriteRune('_')
		}
	}
	return base + "_" + b.String()
}

// VaultEnvVar returns the per-vault variable when set, else base.
func VaultEnvVar(base string, p VaultProfile) string {
	if name := VaultEnvName(base, p); os.Getenv(name) != "" {
		return name
	}
	return base
}

func newID() string {
	b := make([]byte, 16)
	_, _ = rand.Read(b)
	b[6] = (b[6] & 0x0f) | 0x40
	b[8] = (b[8] & 0x3f) | 0x80
	return strings.ToUpper(fmt.Sprintf("%x-%x-%x-%x-%x", b[0:4], b[4:6], b[6:8], b[8:10], b[10:]))
}
