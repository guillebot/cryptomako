package lockremoval

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

type fake struct {
	pending  int
	log      []string
	clock    time.Time
	preserve error
	unmount  error
	retryFix bool
	choices  []Choice
}

func (f *fake) steps() Steps {
	return Steps{
		Pending: func() int { return f.pending },
		Retry: func() {
			f.log = append(f.log, "retry")
			if f.retryFix {
				f.pending = 0
			}
		},
		Ask: func(n int) Choice {
			f.log = append(f.log, "ask")
			c := f.choices[0]
			f.choices = f.choices[1:]
			return c
		},
		Unmount: func() error { f.log = append(f.log, "unmount"); return f.unmount },
		Preserve: func() (string, error) {
			f.log = append(f.log, "preserve")
			if f.preserve != nil {
				return "", f.preserve
			}
			if f.pending > 0 {
				return "/saved", nil
			}
			return "", nil
		},
		Wipe:           func() { f.log = append(f.log, "wipe") },
		RemoveLocation: func() error { f.log = append(f.log, "remove"); return nil },
		Now:            func() time.Time { return f.clock },
		Sleep:          func(d time.Duration) { f.clock = f.clock.Add(d) },
	}
}

func (f *fake) seq() string { return strings.Join(f.log, ",") }

func TestRunIdleRemoves(t *testing.T) {
	f := &fake{}
	out := Run(f.steps(), true)
	if out.Kind != Removed || f.seq() != "unmount,preserve,wipe,remove" {
		t.Fatalf("%v %s", out, f.seq())
	}
}

func TestRunRetryClearsPending(t *testing.T) {
	f := &fake{pending: 2, retryFix: true}
	if out := Run(f.steps(), true); out.Kind != Removed {
		t.Fatalf("%v %s", out, f.seq())
	}
}

func TestRunWaitsFullUploadWindowThenAsks(t *testing.T) {
	f := &fake{pending: 1, choices: []Choice{Wait, Cancel}}
	start := f.clock
	out := Run(f.steps(), true)
	if out.Kind != Cancelled {
		t.Fatalf("%v", out)
	}
	if f.clock.Sub(start) < 2*UploadWait {
		t.Fatalf("waited only %s", f.clock.Sub(start))
	}
	if strings.Contains(f.seq(), "unmount") || strings.Contains(f.seq(), "wipe") {
		t.Fatalf("cancel must leave the mount alone: %s", f.seq())
	}
}

func TestRunKeepLocalPreservesAndSkipsRemoval(t *testing.T) {
	f := &fake{pending: 3, choices: []Choice{KeepLocal}}
	out := Run(f.steps(), true)
	if out.Kind != UnmountedKeepingLocal || out.PreservedAt != "/saved" {
		t.Fatalf("%v", out)
	}
	if !strings.HasSuffix(f.seq(), "ask,unmount,preserve,wipe") {
		t.Fatalf("%s", f.seq())
	}
}

func TestRunPreserveFailureNeverWipes(t *testing.T) {
	f := &fake{pending: 1, choices: []Choice{KeepLocal}, preserve: errors.New("disk full")}
	out := Run(f.steps(), true)
	if out.Kind != RemovalFailed || strings.Contains(f.seq(), "wipe") || strings.Contains(f.seq(), "remove") {
		t.Fatalf("%v %s", out, f.seq())
	}
}

func TestRunUnmountFailureStops(t *testing.T) {
	f := &fake{unmount: errors.New("busy")}
	out := Run(f.steps(), true)
	if out.Kind != UnmountFailed || f.seq() != "unmount" {
		t.Fatalf("%v %s", out, f.seq())
	}
}

func TestRunWithoutRemovalNeverAsks(t *testing.T) {
	f := &fake{pending: 1}
	out := Run(f.steps(), false)
	if out.Kind != UnmountedKeepingLocal || f.seq() != "retry,unmount,preserve,wipe" {
		t.Fatalf("%v %s", out, f.seq())
	}
}

func TestPreserveFiles(t *testing.T) {
	base := t.TempDir()
	now := time.Date(2026, 12, 15, 9, 8, 7, 0, time.Local)
	dir, err := PreserveFiles(map[string][]byte{
		"/docs/a.txt":       []byte("A"),
		"/../../escape.txt": []byte("E"),
	}, base, "Work/Vault", now)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.HasPrefix(dir, base+string(os.PathSeparator)) || !strings.Contains(filepath.Base(dir), "2026-12-15 090807") {
		t.Fatalf("dir %s", dir)
	}
	if b, _ := os.ReadFile(filepath.Join(dir, "docs", "a.txt")); string(b) != "A" {
		t.Fatal("a.txt missing")
	}
	if b, _ := os.ReadFile(filepath.Join(dir, "escape.txt")); string(b) != "E" {
		t.Fatal("escape.txt must land inside the folder")
	}
	if _, err := os.Stat(filepath.Join(base, "..", "escape.txt")); err == nil {
		t.Fatal("path escaped the base folder")
	}
	if d, err := PreserveFiles(nil, base, "x", now); err != nil || d != "" {
		t.Fatalf("empty: %q %v", d, err)
	}
}
