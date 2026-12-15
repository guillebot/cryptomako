package config

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func knownBug(t *testing.T, id, what string) {
	t.Helper()
	if os.Getenv("CRYPTOMAKO_KNOWN_BUGS") == "" {
		t.Skipf("known bug, see review %s: %s (run with CRYPTOMAKO_KNOWN_BUGS=1)", id, what)
	}
}

// copyInterop copies fixtures/interop/vaults-json/<name> into a temp vaults.json.
func copyInterop(t *testing.T, name string) string {
	t.Helper()
	data, err := os.ReadFile(filepath.Join("..", "..", "..", "fixtures", "interop", "vaults-json", name))
	if err != nil {
		t.Fatal(err)
	}
	dst := filepath.Join(t.TempDir(), "vaults.json")
	if err := os.WriteFile(dst, data, 0o600); err != nil {
		t.Fatal(err)
	}
	return dst
}

func TestInteropVaultsJSONFromEveryPlatformLoads(t *testing.T) {
	for _, name := range []string{"linux.json", "macos.json", "windows.json", "minimal.json"} {
		t.Run(name, func(t *testing.T) {
			path := copyInterop(t, name)
			v, err := LoadOrMigrateVaults(path, filepath.Join(t.TempDir(), "no-config.json"))
			if err != nil {
				t.Fatal(err)
			}
			if _, err := os.Stat(path); err != nil {
				t.Fatalf("vaults.json was moved aside as unreadable: %v", err)
			}
			if len(v.Profiles) != 1 {
				t.Fatalf("profiles: %+v", v.Profiles)
			}
			p := v.Profiles[0]
			if p.Settings.Bucket != "vault" || p.Settings.AccessKey != "AKIAEXAMPLE" || p.ID == "" {
				t.Fatalf("profile not parsed: %+v", p)
			}
			if name == "minimal.json" {
				if p.RemoveFromMacWhenLocked || p.Settings.AutoReconnect || p.UsesLegacyStorage {
					t.Fatalf("missing booleans must default to off: %+v", p)
				}
				return
			}
			if !p.RemoveFromMacWhenLocked || !p.Settings.AutoReconnect {
				t.Fatalf("removeFromMacWhenLocked/autoReconnect lost: %+v", p)
			}
			if p.AddedAt.IsZero() {
				t.Fatalf("addedAt not parsed")
			}
			if d := v.Default(); d == nil || d.ID != p.ID {
				t.Fatalf("defaultVaultID not honored")
			}
		})
	}
}

func TestInteropVaultsJSONRoundTripKeepsSharedKeys(t *testing.T) {
	path := copyInterop(t, "windows.json")
	v, err := LoadOrMigrateVaults(path, filepath.Join(t.TempDir(), "none.json"))
	if err != nil {
		t.Fatal(err)
	}
	if err := v.Save(path); err != nil {
		t.Fatal(err)
	}
	data, _ := os.ReadFile(path)
	for _, k := range []string{"\"removeFromMacWhenLocked\": true", "\"autoReconnect\": true", "\"defaultVaultID\"", "\"usesLegacyStorage\""} {
		if !strings.Contains(string(data), k) {
			t.Errorf("round trip lost %s:\n%s", k, data)
		}
	}
}

func TestKnownBugUnknownVaultsJSONKeysDroppedOnSave(t *testing.T) {
	knownBug(t, "M6", "Go drops keys it doesn't know (Windows pathStyle, macOS finderName) when it saves vaults.json (config/vaults.go:80)")
	for _, tc := range []struct{ file, key string }{{"windows.json", "pathStyle"}, {"macos.json", "finderName"}} {
		path := copyInterop(t, tc.file)
		v, err := LoadOrMigrateVaults(path, filepath.Join(t.TempDir(), "none.json"))
		if err != nil {
			t.Fatal(err)
		}
		if err := v.Save(path); err != nil {
			t.Fatal(err)
		}
		data, _ := os.ReadFile(path)
		if !strings.Contains(string(data), tc.key) {
			t.Errorf("%s: %s dropped on save", tc.file, tc.key)
		}
	}
}
