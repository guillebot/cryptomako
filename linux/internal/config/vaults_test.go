package config

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestVaultsMigrateLegacyConfigIdempotent(t *testing.T) {
	dir := t.TempDir()
	cfg := filepath.Join(dir, "config.json")
	store := filepath.Join(dir, "vaults.json")
	if err := os.WriteFile(cfg, []byte(`{"endpoint":"https://s3.example.com","bucket":"photos","prefix":"v/","accessKey":"AK"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	v, err := LoadOrMigrateVaults(store, cfg)
	if err != nil {
		t.Fatal(err)
	}
	if len(v.Profiles) != 1 || v.Profiles[0].Name != LegacyVaultName || !v.Profiles[0].UsesLegacyStorage {
		t.Fatalf("migration: %+v", v.Profiles)
	}
	id := v.Profiles[0].ID
	again, err := LoadOrMigrateVaults(store, cfg)
	if err != nil || len(again.Profiles) != 1 || again.Profiles[0].ID != id {
		t.Fatalf("not idempotent: %+v %v", again, err)
	}
	// vault #1 follows config.json live; config.json untouched.
	_ = os.WriteFile(cfg, []byte(`{"endpoint":"https://s3.example.com","bucket":"photos2","accessKey":"AK"}`), 0o600)
	if s := SettingsFor(again.Profiles[0], cfg); s.Bucket != "photos2" {
		t.Fatalf("live settings: %+v", s)
	}
	info, _ := os.Stat(store)
	if info.Mode().Perm() != 0o600 {
		t.Fatalf("vaults.json mode %v", info.Mode())
	}
}

func TestVaultsFreshInstallEmpty(t *testing.T) {
	dir := t.TempDir()
	v, err := LoadOrMigrateVaults(filepath.Join(dir, "vaults.json"), filepath.Join(dir, "missing.json"))
	if err != nil || len(v.Profiles) != 0 || v.Default() != nil {
		t.Fatalf("%+v %v", v, err)
	}
}

func TestVaultsUnreadableIsReportedAndLeftAlone(t *testing.T) {
	dir := t.TempDir()
	store := filepath.Join(dir, "vaults.json")
	_ = os.WriteFile(store, []byte("{truncated"), 0o600)
	_, err := LoadOrMigrateVaults(store, filepath.Join(dir, "none.json"))
	if err == nil || !strings.Contains(err.Error(), "Nothing was changed") {
		t.Fatalf("want a clear error, got %v", err)
	}
	if data, _ := os.ReadFile(store); string(data) != "{truncated" {
		t.Fatalf("vaults.json must stay untouched, got %q", data)
	}
	if matches, _ := filepath.Glob(store + "*"); len(matches) != 1 {
		t.Fatalf("no new files expected: %v", matches)
	}
}

func TestVaultsMissingFieldsGetDefaults(t *testing.T) {
	dir := t.TempDir()
	store := filepath.Join(dir, "vaults.json")
	_ = os.WriteFile(store, []byte(`{"profiles":[{"name":"A","settings":{"endpoint":"https://s3.example","bucket":"b","accessKey":"k"}},{"name":"L","settings":{"localVaultPath":"/v"}}]}`), 0o600)
	v, err := LoadOrMigrateVaults(store, filepath.Join(dir, "none.json"))
	if err != nil {
		t.Fatal(err)
	}
	if v.Version != 1 || len(v.Profiles) != 2 {
		t.Fatalf("store: %+v", v)
	}
	a, l := v.Profiles[0], v.Profiles[1]
	if a.ID == "" || a.Settings.StorageMode != "s3" || a.Settings.Region != "us-east-1" {
		t.Fatalf("s3 defaults: %+v", a)
	}
	if l.Settings.StorageMode != "local" || l.Settings.Region != "" {
		t.Fatalf("local defaults: %+v", l)
	}
}

func TestVaultNameRules(t *testing.T) {
	others := []string{"Work Photos"}
	for _, bad := range []string{"", "...", ".hidden", "a/b", "tab\tname", strings.Repeat("x", 41), "workphotos", "WORK  PHOTOS"} {
		if VaultNameProblem(bad, others) == "" {
			t.Errorf("%q should be rejected", bad)
		}
	}
	for _, ok := range []string{"Family", "Photos (2026)", "a-b_c.d", "Café"} {
		if p := VaultNameProblem(ok, others); p != "" {
			t.Errorf("%q rejected: %s", ok, p)
		}
	}
	if got := SuggestVaultName(VaultSettings{Bucket: "work photos"}, others); got != "work photos 2" {
		t.Errorf("suggest unique: %q", got)
	}
	if got := SuggestVaultName(VaultSettings{Bucket: "b", Prefix: "x/y/"}, nil); got != "b-y" {
		t.Errorf("suggest prefix: %q", got)
	}
}

func TestVaultsAddRemoveRenameUse(t *testing.T) {
	v := &VaultProfiles{Version: 1}
	a, err := v.Add("", VaultSettings{Endpoint: "https://e", Bucket: "alpha", AccessKey: "k"})
	if err != nil || a.Name != "alpha" || a.Settings.Region != "us-east-1" {
		t.Fatalf("add default name: %+v %v", a, err)
	}
	aID := a.ID
	if _, err := v.Add("ALPHA", VaultSettings{Endpoint: "https://e", Bucket: "x"}); err == nil {
		t.Fatal("duplicate name accepted")
	}
	b, _ := v.Add("Beta", VaultSettings{Endpoint: "https://e", Bucket: "beta"})
	bID := b.ID
	if err := v.Use("beta"); err != nil || v.Default().ID != bID {
		t.Fatal("use")
	}
	if err := v.Rename(bID, "alpha"); err == nil {
		t.Fatal("rename to duplicate accepted")
	}
	if err := v.Rename("Beta", "Gamma (2)"); err != nil {
		t.Fatal(err)
	}
	if p, _ := v.Find("gamma(2)"); p == nil || p.ID != bID {
		t.Fatal("find by folder key")
	}
	if _, err := v.Remove("Gamma (2)"); err != nil || v.DefaultVaultID != nil {
		t.Fatal("remove clears default")
	}
	if v.Default().ID != aID {
		t.Fatal("default falls back to first")
	}
}

func TestVaultEnvName(t *testing.T) {
	p := VaultProfile{Name: "Work Photos-1"}
	if got := VaultEnvName(EnvPassword, p); got != "CRYPTOMAKO_PASSWORD_WORK_PHOTOS_1" {
		t.Fatal(got)
	}
	t.Setenv("CRYPTOMAKO_PASSWORD_WORK_PHOTOS_1", "x")
	if VaultEnvVar(EnvPassword, p) != "CRYPTOMAKO_PASSWORD_WORK_PHOTOS_1" {
		t.Fatal("per-vault env not preferred")
	}
}

// The macOS app writes vaults.json; Linux must read the same shape.
func TestVaultsReadsMacOSShape(t *testing.T) {
	dir := t.TempDir()
	store := filepath.Join(dir, "vaults.json")
	mac := `{"defaultVaultID":"B","profiles":[{"addedAt":"2026-12-11T10:00:00Z","domainIdentifier":"cryptomako.x","id":"A","name":"CryptoMako","settings":{"accessKey":"AK","autoReconnect":true,"bucket":"b","endpoint":"https://e","prefix":"","region":"us-east-1","storageMode":"s3"},"usesLegacyStorage":true},{"addedAt":"2026-12-11T10:00:00Z","id":"B","name":"Work","settings":{"accessKey":"AK","autoReconnect":false,"bucket":"w","endpoint":"https://e","prefix":"p/","region":"us-east-1","storageMode":"s3"},"usesLegacyStorage":false}],"version":1}`
	_ = os.WriteFile(store, []byte(mac), 0o600)
	v, err := LoadOrMigrateVaults(store, filepath.Join(dir, "none.json"))
	if err != nil || len(v.Profiles) != 2 || v.Default().Name != "Work" {
		t.Fatalf("%+v %v", v, err)
	}
}

func TestVaultsRemoveWhenLockedKey(t *testing.T) {
	dir := t.TempDir()
	store := filepath.Join(dir, "vaults.json")
	mac := `{"defaultVaultID":"A","profiles":[{"id":"A","name":"Docs","removeFromMacWhenLocked":true,"settings":{"autoReconnect":true,"bucket":"b","storageMode":"s3"}},{"id":"B","name":"Old","settings":{"bucket":"c","storageMode":"s3"}}],"version":1}`
	_ = os.WriteFile(store, []byte(mac), 0o600)
	v, err := LoadOrMigrateVaults(store, filepath.Join(dir, "none.json"))
	if err != nil {
		t.Fatal(err)
	}
	a, _ := v.Find("Docs")
	b, _ := v.Find("Old")
	if !a.RemoveFromMacWhenLocked || !a.Settings.AutoReconnect || b.RemoveFromMacWhenLocked {
		t.Fatalf("decoded %+v %+v", a, b)
	}
	a.RemoveFromMacWhenLocked = false
	b.RemoveFromMacWhenLocked = true
	if err := v.Save(store); err != nil {
		t.Fatal(err)
	}
	raw, _ := os.ReadFile(store)
	if !strings.Contains(string(raw), `"removeFromMacWhenLocked": true`) && !strings.Contains(string(raw), `"removeFromMacWhenLocked":true`) {
		t.Fatalf("key not written with the macOS name: %s", raw)
	}
	v2, _ := LoadOrMigrateVaults(store, filepath.Join(dir, "none.json"))
	a2, _ := v2.Find("Docs")
	b2, _ := v2.Find("Old")
	if a2.RemoveFromMacWhenLocked || !b2.RemoveFromMacWhenLocked {
		t.Fatalf("round trip %+v %+v", a2, b2)
	}
}

func TestVaultsAddRefusesPlainHTTP(t *testing.T) {
	v := &VaultProfiles{Version: 1}
	for _, ep := range []string{"http://s3.example.com", "HTTP://127.0.0.1:9000", "https://key:secret@s3.example.com", ""} {
		if _, err := v.Add("x", VaultSettings{StorageMode: "s3", Endpoint: ep, Bucket: "b", AccessKey: "k"}); err == nil {
			t.Errorf("%q was accepted", ep)
		}
	}
	if len(v.Profiles) != 0 {
		t.Fatalf("nothing may be added: %+v", v.Profiles)
	}
	if _, err := v.Add("ok", VaultSettings{StorageMode: "s3", Endpoint: "https://s3.example.com", Bucket: "b", AccessKey: "k"}); err != nil {
		t.Fatal(err)
	}
	if _, err := v.Add("local", VaultSettings{StorageMode: "local", LocalVaultPath: "/v"}); err != nil {
		t.Fatal(err)
	}
}
