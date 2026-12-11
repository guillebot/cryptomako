package vault

import (
	"errors"
	"fmt"
)

// ErrInvalidName is returned for cleartext names that break the shared rules.
var ErrInvalidName = errors.New("vault: invalid name")

// ValidateName enforces the cleartext name rules shared with the macOS,
// Windows and iOS clients. A decrypted name is authentic, not safe: anyone with
// the vault key can encrypt "..", a slash, or control characters. Such names are
// never listed and never written (fail closed).
func ValidateName(name string) error {
	switch {
	case name == "":
		return fmt.Errorf("%w: name is empty", ErrInvalidName)
	case name == "." || name == "..":
		return fmt.Errorf("%w: name is %q", ErrInvalidName, name)
	}
	for _, r := range name {
		if r == '/' {
			return fmt.Errorf("%w: name contains \"/\"", ErrInvalidName)
		}
		// C0 (incl. NUL), DEL, C1.
		if r < 0x20 || (r >= 0x7f && r <= 0x9f) {
			return fmt.Errorf("%w: name contains NUL or a control character", ErrInvalidName)
		}
	}
	return nil
}
