package cmd

import (
	"context"
	"fmt"
	"os"
	"os/signal"
	"path/filepath"
	"sync"
	"syscall"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/fusefs"
	"github.com/guillebot/cryptomako/linux/internal/lockremoval"
	"github.com/guillebot/cryptomako/linux/internal/s3"
	"github.com/guillebot/cryptomako/linux/internal/vault"
	"github.com/spf13/cobra"
)

var (
	flagMountPoint       string
	flagAllowOther       bool
	flagMountRW          bool
	flagMountAuto        bool
	flagMountRoot        string
	flagMountRemove      bool
	flagReconnectSeconds int
)

var mountCmd = &cobra.Command{
	Use:   "mount",
	Short: "Mount a vault as a cleartext FUSE filesystem",
	Long: `Mount unlocks the vault and exposes cleartext names/contents via FUSE.
Ciphertext never appears in the mount.

Default is read-only (--ro implied). Pass --rw for create/write/rename/unlink/mkdir;
each mutating op encrypts and PutObject/DeleteObject on the store and fails closed
if the remote op fails (no silent local-only success).

Without --mountpoint, a vault profile mounts at ~/CryptoMako/<vault name>.
--auto mounts every vault with auto-connect on ("cryptomako vaults set NAME
--auto-connect on") under --mount-root, retrying until its storage is reachable.

Ctrl-C (or SIGTERM) locks: the vault is unmounted. Changes that never reached the
vault are copied to ~/CryptoMako unsynced/<vault> <time>/ instead of being dropped.
With "remove when locked" on (vaults set NAME --remove-when-locked on), CryptoMako
first waits up to 45 s for uploads, asks Keep waiting / Unmount without removing /
Cancel if some are still pending, then wipes cached data and removes the mount folder.

Requires Linux with /dev/fuse (libfuse userspace).`,
	RunE: func(cmd *cobra.Command, args []string) error {
		ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
		defer stop()
		if flagMountAuto {
			return runAutoMounts(ctx)
		}
		p, err := selectedProfile()
		if err != nil {
			return err
		}
		cfg, err := resolveConnection()
		if err != nil {
			return err
		}
		name, remove := "vault", flagMountRemove
		if p != nil {
			name = p.Name
			remove = remove || p.RemoveFromMacWhenLocked
		}
		mp, created, err := mountPointFor(flagMountPoint, p)
		if err != nil {
			return err
		}
		session, err := vault.Unlock(cfg)
		if err != nil {
			return err
		}
		defer session.Close()
		return serveMount(ctx, &mountJob{name: name, mountpoint: mp, created: created, remove: remove, session: session})
	},
}

// mountPointFor returns the mountpoint (creating ~/CryptoMako/<name> for profiles).
func mountPointFor(explicit string, p *config.VaultProfile) (string, bool, error) {
	if explicit != "" {
		return explicit, false, nil
	}
	if p == nil {
		return "", false, fmt.Errorf("missing --mountpoint")
	}
	root := flagMountRoot
	if root == "" {
		home, err := os.UserHomeDir()
		if err != nil {
			return "", false, err
		}
		root = filepath.Join(home, "CryptoMako")
	}
	mp := filepath.Join(root, config.NormalizeVaultName(p.Name))
	if _, err := os.Stat(mp); err == nil {
		return mp, false, nil
	}
	if err := os.MkdirAll(mp, 0o700); err != nil {
		return "", false, err
	}
	return mp, true, nil
}

type mountJob struct {
	name       string
	mountpoint string
	created    bool
	remove     bool
	session    *vault.Session
}

var promptMu sync.Mutex

// serveMount mounts and blocks until the vault is locked (signal) or unmounted externally.
func serveMount(ctx context.Context, j *mountJob) error {
	m, err := fusefs.Start(j.mountpoint, j.session, fusefs.Options{AllowOther: flagAllowOther, ReadWrite: flagMountRW})
	if err != nil {
		return err
	}
	mode := "ro"
	if flagMountRW {
		mode = "rw"
	}
	fmt.Fprintf(os.Stderr, "[%s] mounted format-%d %s at %s (%s)%s\n", j.name, j.session.Format, j.session.CipherCombo,
		j.mountpoint, mode, map[bool]string{true: ", remove when locked", false: ""}[j.remove])
	for {
		select {
		case <-m.Done():
			// Unmounted from outside (fusermount -u): nothing can be retried any more.
			out := lockAfterUnmount(j, m)
			report(j, out)
			return out.Err
		case <-ctx.Done():
		}
		out := lockMount(j, m)
		report(j, out)
		if out.Kind != lockremoval.Cancelled {
			return out.Err
		}
		// Cancelled: keep serving; the next Ctrl-C asks again.
		next, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
		ctx = next
		defer stop()
	}
}

func lockSteps(j *mountJob, m *fusefs.Mounted) lockremoval.Steps {
	return lockremoval.Steps{
		Pending: m.Tracker.Pending,
		Retry:   func() { m.Tracker.RetryDirty() },
		Ask: func(pending int) lockremoval.Choice {
			promptMu.Lock()
			defer promptMu.Unlock()
			fmt.Fprintf(os.Stderr, "[%s] %d change(s) haven't reached the vault yet, so it can't be removed from this computer without losing them.\n", j.name, pending)
			ans, ok := askLine("  [w] keep waiting, [u] unmount without removing (unsynced files are saved), [c] cancel lock: ")
			if !ok {
				return lockremoval.KeepLocal // no terminal: unmount, keep unsynced data, never hang a service stop
			}
			switch ans {
			case "w", "wait", "":
				return lockremoval.Wait
			case "c", "cancel":
				return lockremoval.Cancel
			}
			return lockremoval.KeepLocal
		},
		Unmount: m.Unmount,
		Preserve: func() (string, error) {
			dir, err := lockremoval.PreserveFiles(m.Tracker.Unsynced(), lockremoval.DefaultUnsyncedDir(), j.name, time.Now())
			if err == nil {
				m.Tracker.ForgetUnsynced()
			}
			return dir, err
		},
		Wipe: m.Tracker.WipeCaches,
		RemoveLocation: func() error {
			if !j.created {
				return nil // a folder the user chose stays; it is empty once unmounted
			}
			if err := os.Remove(j.mountpoint); err != nil && !os.IsNotExist(err) {
				return err
			}
			return nil
		},
	}
}

func lockMount(j *mountJob, m *fusefs.Mounted) lockremoval.Outcome {
	if j.remove {
		fmt.Fprintf(os.Stderr, "[%s] locking: waiting for uploads (up to %s)…\n", j.name, lockremoval.UploadWait)
	}
	return lockremoval.Run(lockSteps(j, m), j.remove)
}

// lockAfterUnmount handles an external unmount: save unsynced data, then wipe.
func lockAfterUnmount(j *mountJob, m *fusefs.Mounted) lockremoval.Outcome {
	s := lockSteps(j, m)
	s.Unmount = func() error { return nil }
	s.Retry = nil
	s.Ask = func(int) lockremoval.Choice { return lockremoval.KeepLocal }
	return lockremoval.Run(s, false)
}

func report(j *mountJob, out lockremoval.Outcome) {
	switch out.Kind {
	case lockremoval.Removed:
		fmt.Fprintf(os.Stderr, "[%s] locked and removed from this computer\n", j.name)
	case lockremoval.UnmountedKeepingLocal:
		fmt.Fprintf(os.Stderr, "[%s] locked (unmounted)\n", j.name)
	case lockremoval.Cancelled:
		fmt.Fprintf(os.Stderr, "[%s] lock cancelled: still mounted at %s\n", j.name, j.mountpoint)
	case lockremoval.RemovalFailed:
		fmt.Fprintf(os.Stderr, "[%s] locked, but removing it from this computer failed: %v\n", j.name, out.Err)
	case lockremoval.UnmountFailed:
		fmt.Fprintf(os.Stderr, "[%s] unmount failed (still mounted; close files using it and retry): %v\n", j.name, out.Err)
	}
	if out.PreservedAt != "" {
		fmt.Fprintf(os.Stderr, "[%s] files that never reached the vault were saved to %s\n", j.name, out.PreservedAt)
	}
}

// runAutoMounts mounts every auto-connect vault and retries each until its
// storage is reachable (network or 5xx errors); auth/bucket errors stop that vault.
func runAutoMounts(ctx context.Context) error {
	v, err := loadVaults()
	if err != nil {
		return err
	}
	// Resolve every vault first: Resolve scrubs secret env vars, and vaults
	// without their own CRYPTOMAKO_PASSWORD_<NAME> share the unsuffixed ones.
	shared := map[string]string{}
	for _, n := range []string{flagPasswordEnv, flagSecretKeyEnv} {
		shared[n] = os.Getenv(n)
	}
	type job struct {
		p   config.VaultProfile
		cfg config.Config
	}
	var jobs []job
	for _, p := range v.Profiles {
		if !p.Settings.AutoReconnect {
			continue
		}
		for n, val := range shared {
			if val != "" {
				_ = os.Setenv(n, val)
			}
		}
		cfg, err := config.Resolve(requestForProfile(p))
		if err != nil {
			fmt.Fprintf(os.Stderr, "[%s] %v\n", p.Name, err)
			continue
		}
		jobs = append(jobs, job{p, cfg})
	}
	for n := range shared {
		_ = os.Unsetenv(n)
	}
	if len(jobs) == 0 {
		return fmt.Errorf("no vault with auto-connect on could be mounted (cryptomako vaults set NAME --auto-connect on; passwords in CRYPTOMAKO_PASSWORD_<NAME>)")
	}
	var wg sync.WaitGroup
	for _, j := range jobs {
		j := j
		wg.Add(1)
		go func() {
			defer wg.Done()
			if err := autoMountOne(ctx, j.p, j.cfg); err != nil {
				fmt.Fprintf(os.Stderr, "[%s] %s\n", j.p.Name, s3.Explain(err, j.p.Settings.Bucket))
			}
		}()
	}
	wg.Wait()
	return nil
}

func autoMountOne(ctx context.Context, p config.VaultProfile, cfg config.Config) error {
	var err error
	wait := time.Duration(flagReconnectSeconds) * time.Second
	var session *vault.Session
	for {
		session, err = vault.Unlock(cfg)
		if err == nil {
			break
		}
		if !s3.IsTransient(err) {
			return err
		}
		fmt.Fprintf(os.Stderr, "[%s] storage not reachable (%s); retrying in %s\n", p.Name, s3.Explain(err, p.Settings.Bucket), wait)
		select {
		case <-ctx.Done():
			return nil
		case <-time.After(wait):
		}
	}
	defer session.Close()
	mp, created, err := mountPointFor("", &p)
	if err != nil {
		return err
	}
	return serveMount(ctx, &mountJob{name: p.Name, mountpoint: mp, created: created,
		remove: p.RemoveFromMacWhenLocked || flagMountRemove, session: session})
}

func init() {
	mountCmd.Flags().StringVar(&flagMountPoint, "mountpoint", "", "Directory to mount onto (must exist, empty; default ~/CryptoMako/<vault>)")
	mountCmd.Flags().BoolVar(&flagAllowOther, "allow-other", false, "Allow other users (needs fuse.conf user_allow_other)")
	mountCmd.Flags().BoolVar(&flagMountRW, "rw", false, "Writable mount (fail-closed remote put/delete)")
	mountCmd.Flags().BoolVar(&flagMountAuto, "auto", false, "Mount every vault with auto-connect on, retrying until reachable")
	mountCmd.Flags().StringVar(&flagMountRoot, "mount-root", "", "Parent folder for per-vault mountpoints (default ~/CryptoMako)")
	mountCmd.Flags().BoolVar(&flagMountRemove, "remove-when-locked", false, "Remove from this computer when locked, even if the vault setting is off")
	mountCmd.Flags().IntVar(&flagReconnectSeconds, "reconnect-interval", 20, "Seconds between retries while the storage is unreachable (--auto)")
	Root.AddCommand(mountCmd)
}
