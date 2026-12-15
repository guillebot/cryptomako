package config

import (
	"bytes"
	"encoding/json"
	"sort"
)

// Unknown-key preservation for vaults.json: other platforms (and newer
// versions) write keys this build does not know, e.g. Windows "pathStyle" or
// macOS "finderName". They are kept on load and written back on save.

type extraKeys map[string]json.RawMessage

// splitExtras returns the keys of data that are not in known.
func splitExtras(data []byte, known ...string) (extraKeys, error) {
	var all map[string]json.RawMessage
	if err := json.Unmarshal(data, &all); err != nil {
		return nil, err
	}
	for _, k := range known {
		delete(all, k)
	}
	if len(all) == 0 {
		return nil, nil
	}
	return all, nil
}

// withExtras appends extra keys (sorted) to a marshalled JSON object.
func withExtras(obj []byte, extra extraKeys) ([]byte, error) {
	if len(extra) == 0 {
		return obj, nil
	}
	keys := make([]string, 0, len(extra))
	for k := range extra {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	var b bytes.Buffer
	trimmed := bytes.TrimRight(obj, " \n\t")
	b.Write(trimmed[:len(trimmed)-1]) // drop "}"
	empty := bytes.Equal(bytes.TrimSpace(trimmed), []byte("{}"))
	for i, k := range keys {
		if !empty || i > 0 {
			b.WriteByte(',')
		}
		kb, _ := json.Marshal(k)
		b.Write(kb)
		b.WriteByte(':')
		b.Write(extra[k])
	}
	b.WriteByte('}')
	return b.Bytes(), nil
}

type vaultSettingsJSON VaultSettings

// UnmarshalJSON keeps unknown keys.
func (s *VaultSettings) UnmarshalJSON(data []byte) error {
	var v vaultSettingsJSON
	if err := json.Unmarshal(data, &v); err != nil {
		return err
	}
	extra, err := splitExtras(data, "storageMode", "endpoint", "region", "bucket", "prefix", "accessKey", "localVaultPath", "autoReconnect")
	if err != nil {
		return err
	}
	*s = VaultSettings(v)
	s.extra = extra
	return nil
}

// MarshalJSON writes unknown keys back.
func (s VaultSettings) MarshalJSON() ([]byte, error) {
	obj, err := json.Marshal(vaultSettingsJSON(s))
	if err != nil {
		return nil, err
	}
	return withExtras(obj, s.extra)
}

type vaultProfileJSON VaultProfile

// UnmarshalJSON keeps unknown keys.
func (p *VaultProfile) UnmarshalJSON(data []byte) error {
	var v vaultProfileJSON
	if err := json.Unmarshal(data, &v); err != nil {
		return err
	}
	extra, err := splitExtras(data, "id", "name", "settings", "domainIdentifier", "usesLegacyStorage", "addedAt", "removeFromMacWhenLocked")
	if err != nil {
		return err
	}
	*p = VaultProfile(v)
	p.extra = extra
	return nil
}

// MarshalJSON writes unknown keys back.
func (p VaultProfile) MarshalJSON() ([]byte, error) {
	obj, err := json.Marshal(vaultProfileJSON(p))
	if err != nil {
		return nil, err
	}
	return withExtras(obj, p.extra)
}

type vaultProfilesJSON VaultProfiles

// UnmarshalJSON keeps unknown keys.
func (v *VaultProfiles) UnmarshalJSON(data []byte) error {
	var raw vaultProfilesJSON
	if err := json.Unmarshal(data, &raw); err != nil {
		return err
	}
	extra, err := splitExtras(data, "version", "profiles", "syncVolumeVaultID", "defaultVaultID")
	if err != nil {
		return err
	}
	*v = VaultProfiles(raw)
	v.extra = extra
	return nil
}

// MarshalJSON writes unknown keys back.
func (v VaultProfiles) MarshalJSON() ([]byte, error) {
	obj, err := json.Marshal(vaultProfilesJSON(v))
	if err != nil {
		return nil, err
	}
	return withExtras(obj, v.extra)
}
