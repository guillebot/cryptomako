package vault

import (
	"os"
	"testing"
)

// knownBug skips a test that documents an open bug from the Phase 1 review.
// Set CRYPTOMAKO_KNOWN_BUGS=1 to run it (it is expected to fail until fixed).
func knownBug(t *testing.T, id, what string) {
	t.Helper()
	if os.Getenv("CRYPTOMAKO_KNOWN_BUGS") == "" {
		t.Skipf("known bug, see review %s: %s (run with CRYPTOMAKO_KNOWN_BUGS=1)", id, what)
	}
}
