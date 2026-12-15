// Package lockremoval runs "remove when locked" for a mount (same flow as the
// macOS and Windows apps): wait for uploads, ask when something is still pending,
// unmount, keep unsynced data in a folder (never dropped), then wipe local copies.
package lockremoval

import (
	"fmt"
	"os"
	"path"
	"path/filepath"
	"strings"
	"time"
)

// UploadWait bounds the wait for pending uploads before asking (macOS: 45 s).
const UploadWait = 45 * time.Second

// Choice is the answer when uploads are still pending.
type Choice int

const (
	// Wait keeps waiting for uploads (asks again after another UploadWait).
	Wait Choice = iota
	// Cancel keeps the vault mounted and unlocked.
	Cancel
	// KeepLocal unmounts without removing local copies.
	KeepLocal
)

// Kind is what happened.
type Kind int

const (
	Removed Kind = iota
	Cancelled
	UnmountedKeepingLocal
	RemovalFailed
	UnmountFailed
)

// Outcome of Run. PreservedAt is the folder unsynced files were copied to, if any.
type Outcome struct {
	Kind        Kind
	PreservedAt string
	Err         error
}

// Steps are the mount-specific actions. Pending/Retry/Unmount are required.
type Steps struct {
	Pending        func() int
	Retry          func()
	Ask            func(pending int) Choice
	Unmount        func() error
	Preserve       func() (string, error) // saves unsynced data; "" when there was none
	Wipe           func()                 // zeroes in-memory caches
	RemoveLocation func() error           // deletes the mountpoint folder etc.
	Sleep          func(time.Duration)
	Now            func() time.Time
	UploadWait     time.Duration
	Poll           time.Duration
}

func (s *Steps) defaults() {
	if s.Sleep == nil {
		s.Sleep = time.Sleep
	}
	if s.Now == nil {
		s.Now = time.Now
	}
	if s.UploadWait <= 0 {
		s.UploadWait = UploadWait
	}
	if s.Poll <= 0 {
		s.Poll = time.Second
	}
	if s.Ask == nil {
		s.Ask = func(int) Choice { return KeepLocal }
	}
}

// WaitIdle polls Pending (retrying failed uploads) until it is zero or timeout passes.
func (s *Steps) WaitIdle(timeout time.Duration) int {
	s.defaults()
	deadline := s.Now().Add(timeout)
	for {
		n := s.Pending()
		if n == 0 {
			return 0
		}
		if !s.Now().Before(deadline) {
			return n
		}
		if s.Retry != nil {
			s.Retry()
			if n = s.Pending(); n == 0 {
				return 0
			}
		}
		s.Sleep(s.Poll)
	}
}

// Run locks one mount. With remove=false it only unmounts and keeps unsynced data.
func Run(s Steps, remove bool) Outcome {
	s.defaults()
	keep := !remove
	if remove {
		for {
			pending := s.WaitIdle(s.UploadWait)
			if pending == 0 {
				break
			}
			switch s.Ask(pending) {
			case Wait:
				continue
			case Cancel:
				return Outcome{Kind: Cancelled}
			default:
				keep = true
			}
			break
		}
	} else if s.Retry != nil && s.Pending() > 0 {
		s.Retry() // one last fail-closed attempt before unmounting
	}
	if err := s.Unmount(); err != nil {
		return Outcome{Kind: UnmountFailed, Err: err}
	}
	out := Outcome{Kind: UnmountedKeepingLocal}
	if s.Preserve != nil {
		p, err := s.Preserve()
		if err != nil {
			// Never wipe data that could not be saved.
			return Outcome{Kind: RemovalFailed, Err: fmt.Errorf("saving unsynced files: %w", err)}
		}
		out.PreservedAt = p
	}
	if s.Wipe != nil {
		s.Wipe()
	}
	if keep {
		return out
	}
	if s.RemoveLocation != nil {
		if err := s.RemoveLocation(); err != nil {
			return Outcome{Kind: RemovalFailed, PreservedAt: out.PreservedAt, Err: err}
		}
	}
	out.Kind = Removed
	return out
}

// DefaultUnsyncedDir is ~/CryptoMako unsynced.
func DefaultUnsyncedDir() string {
	home, err := os.UserHomeDir()
	if err != nil {
		return "CryptoMako unsynced"
	}
	return filepath.Join(home, "CryptoMako unsynced")
}

// PreserveFiles writes files (cleartext vault path → data) into a new folder
// "<vault> <yyyy-MM-dd HHmmss>" under baseDir and returns it. No files → "".
func PreserveFiles(files map[string][]byte, baseDir, vaultName string, now time.Time) (string, error) {
	if len(files) == 0 {
		return "", nil
	}
	name := strings.Map(func(r rune) rune {
		if r == '/' || r == 0 {
			return '-'
		}
		return r
	}, vaultName)
	if name == "" {
		name = "vault"
	}
	dir := filepath.Join(baseDir, name+" "+now.Format("2006-01-02 150405"))
	for i := 2; ; i++ {
		if _, err := os.Stat(dir); os.IsNotExist(err) {
			break
		}
		dir = filepath.Join(baseDir, fmt.Sprintf("%s %s %d", name, now.Format("2006-01-02 150405"), i))
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return "", err
	}
	for p, data := range files {
		clean := path.Clean("/" + p) // vault paths are absolute; never escape dir
		rel := strings.TrimPrefix(clean, "/")
		if rel == "" {
			rel = "unnamed"
		}
		dst := filepath.Join(dir, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(dst), 0o700); err != nil {
			return dir, err
		}
		if err := os.WriteFile(dst, data, 0o600); err != nil {
			return dir, err
		}
	}
	return dir, nil
}
