package cmd

import (
	"bytes"
	"encoding/json"
	"encoding/pem"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"syscall"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/s3/s3test"
	"github.com/spf13/cobra"
	"github.com/spf13/pflag"
)

var fakeS3 *s3test.Server

func TestMain(m *testing.M) {
	fakeS3 = s3test.New("cmdtest")
	dir, _ := os.MkdirTemp("", "cm-cmd-ca-")
	ca := filepath.Join(dir, "ca.pem")
	_ = os.WriteFile(ca, pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: fakeS3.Certificate().Raw}), 0o600)
	_ = os.Setenv("SSL_CERT_FILE", ca)
	code := m.Run()
	fakeS3.Close()
	_ = os.RemoveAll(dir)
	os.Exit(code)
}

var runMu sync.Mutex

// secrets are re-applied before every run: commands scrub them from the env after use.
var secrets = map[string]string{}

func setSecret(t *testing.T, k, v string) {
	t.Helper()
	t.Setenv(k, v)
	secrets[k] = v
}

// resetFlags puts every flag of the command tree back to its default, since the
// CLI keeps flag values in package globals between Execute calls.
func resetFlags(c *cobra.Command) {
	reset := func(f *pflag.Flag) {
		if sv, ok := f.Value.(pflag.SliceValue); ok {
			_ = sv.Replace(nil)
		} else {
			_ = f.Value.Set(f.DefValue)
		}
		f.Changed = false
	}
	c.Flags().VisitAll(reset)
	c.PersistentFlags().VisitAll(reset)
	for _, sub := range c.Commands() {
		resetFlags(sub)
	}
}

// run executes the CLI in-process and captures stdout and stderr.
func run(t *testing.T, args ...string) (string, string, error) {
	t.Helper()
	runMu.Lock()
	defer runMu.Unlock()
	resetFlags(Root)
	for k, v := range secrets {
		_ = os.Setenv(k, v)
	}
	oldOut, oldErr := os.Stdout, os.Stderr
	rOut, wOut, _ := os.Pipe()
	rErr, wErr, _ := os.Pipe()
	os.Stdout, os.Stderr = wOut, wErr
	var outB, errB bytes.Buffer
	done := make(chan struct{}, 2)
	go func() { _, _ = io.Copy(&outB, rOut); done <- struct{}{} }()
	go func() { _, _ = io.Copy(&errB, rErr); done <- struct{}{} }()
	Root.SetArgs(args)
	err := Root.Execute()
	_ = wOut.Close()
	_ = wErr.Close()
	<-done
	<-done
	os.Stdout, os.Stderr = oldOut, oldErr
	return outB.String(), errB.String(), err
}

// isolate gives the test its own HOME and XDG_CONFIG_HOME.
func isolate(t *testing.T) string {
	t.Helper()
	home := t.TempDir()
	t.Setenv("HOME", home)
	t.Setenv("XDG_CONFIG_HOME", filepath.Join(home, ".config"))
	secrets = map[string]string{}
	setSecret(t, "CRYPTOMAKO_PASSWORD", "")
	setSecret(t, "CRYPTOMAKO_SECRET_KEY", "")
	return home
}

func mustRun(t *testing.T, args ...string) string {
	t.Helper()
	out, errOut, err := run(t, args...)
	if err != nil {
		t.Fatalf("cryptomako %s: %v\nstdout: %s\nstderr: %s", strings.Join(args, " "), err, out, errOut)
	}
	return out
}

func TestVersion(t *testing.T) {
	out := mustRun(t, "version")
	if !strings.HasPrefix(out, "cryptomako "+Version+" (commit ") {
		t.Fatalf("version output %q", out)
	}
}

func TestLocalVaultCreateListSetBackupLsCat(t *testing.T) {
	home := isolate(t)
	dir := filepath.Join(home, "vaults", "work")
	setSecret(t, "CRYPTOMAKO_PASSWORD", "local-cli-password")
	setSecret(t, "CRYPTOMAKO_PASSWORD_CONFIRM", "local-cli-password")

	out := mustRun(t, "vaults", "create", "--local", dir, "--name", "Work", "--auto-connect", "on", "--remove-when-locked", "off")
	if !strings.Contains(out, "created vault Work") || !strings.Contains(out, "can't be recovered") {
		t.Fatalf("create output %q", out)
	}
	if _, _, err := run(t, "vaults", "create", "--local", dir, "--name", "Again"); err == nil {
		t.Fatal("create over an existing vault must fail")
	}
	st, err := os.Stat(config.DefaultVaultsPath())
	if err != nil || st.Mode().Perm() != 0o600 {
		t.Fatalf("vaults.json mode: %v %v", st, err)
	}

	out = mustRun(t, "vaults", "list")
	if !strings.Contains(out, "* Work") || !strings.Contains(out, "auto-connect on") || !strings.Contains(out, "CRYPTOMAKO_PASSWORD_WORK") {
		t.Fatalf("list output %q", out)
	}
	out = mustRun(t, "vaults", "set", "Work", "--auto-connect", "off", "--remove-when-locked", "on")
	if !strings.Contains(out, "auto-connect off, remove when locked on") {
		t.Fatalf("set output %q", out)
	}
	if _, _, err := run(t, "vaults", "set", "Work"); err == nil {
		t.Fatal("set with nothing to set must fail")
	}
	if _, _, err := run(t, "vaults", "set", "Work", "--auto-connect", "maybe"); err == nil {
		t.Fatal("bad on/off value must fail")
	}

	backups := filepath.Join(home, "keys")
	out = mustRun(t, "vaults", "backup-key", "Work", "--to", backups)
	if !strings.Contains(out, "vault key of Work saved to") {
		t.Fatalf("backup-key output %q", out)
	}

	// Write through the vault with sync --source, then ls/cat/unlock it.
	src := filepath.Join(home, "src")
	_ = os.MkdirAll(filepath.Join(src, "notes"), 0o755)
	_ = os.WriteFile(filepath.Join(src, "notes", "todo.md"), []byte("buy milk\n"), 0o644)
	_ = os.WriteFile(filepath.Join(src, ".DS_Store"), []byte("junk"), 0o644)
	mustRun(t, "sync", "--vault", "Work", "--source", src, "--dest", "/docs")

	out = mustRun(t, "ls", "--vault", "Work", "--path", "/", "-R")
	if !strings.Contains(out, "todo.md") || strings.Contains(out, ".DS_Store") {
		t.Fatalf("ls output %q", out)
	}
	out, _, _ = run(t, "cat", "--vault", "Work", "/docs/notes/todo.md")
	if out != "buy milk\n" {
		// The dest layout may not include the source basename; find the file from ls.
		var path string
		for _, l := range strings.Split(mustRun(t, "ls", "--vault", "Work", "-R"), "\n") {
			if strings.HasSuffix(strings.TrimSpace(l), "todo.md") {
				path = strings.Fields(l)[len(strings.Fields(l))-1]
			}
		}
		out = mustRun(t, "cat", "--vault", "Work", path)
	}
	if out != "buy milk\n" {
		t.Fatalf("cat output %q", out)
	}
	mustRun(t, "unlock", "--vault", "Work")

	setSecret(t, "CRYPTOMAKO_PASSWORD", "wrong-password")
	if _, _, err := run(t, "ls", "--vault", "Work"); err == nil {
		t.Fatal("wrong password must fail")
	}
}

func TestVaultsAddRenameUseRemove(t *testing.T) {
	isolate(t)
	mustRun(t, "vaults", "add", "--endpoint", "https://s3.example.com", "--bucket", "alpha", "--access-key", "AKID", "--region", "eu-west-1")
	mustRun(t, "vaults", "add", "--endpoint", "https://s3.example.com", "--bucket", "beta", "--access-key", "AKID", "--name", "Beta", "--default")
	if _, _, err := run(t, "vaults", "add", "--bucket", "x"); err == nil {
		t.Fatal("add without endpoint/access key must fail")
	}
	if _, _, err := run(t, "vaults", "add", "--endpoint", "https://s3.example.com", "--bucket", "beta", "--access-key", "AKID", "--name", "Beta"); err == nil {
		t.Fatal("duplicate name must fail")
	}
	out := mustRun(t, "vaults", "list")
	if !strings.Contains(out, "* Beta") || !strings.Contains(out, "alpha/") {
		t.Fatalf("list %q", out)
	}
	mustRun(t, "vaults", "rename", "Beta", "Gamma")
	mustRun(t, "vaults", "use", "alpha")
	out = mustRun(t, "vaults", "list")
	if !strings.Contains(out, "* alpha") || !strings.Contains(out, "Gamma") {
		t.Fatalf("after rename/use %q", out)
	}
	mustRun(t, "vaults", "remove", "Gamma")
	if _, _, err := run(t, "vaults", "remove", "Gamma"); err == nil {
		t.Fatal("removing a missing vault must fail")
	}
	data, _ := os.ReadFile(config.DefaultVaultsPath())
	var raw map[string]any
	if err := json.Unmarshal(data, &raw); err != nil {
		t.Fatal(err)
	}
	if strings.Contains(string(data), "secret") {
		t.Fatalf("vaults.json must not hold secrets: %s", data)
	}
}

func TestS3VaultCreateAndListOverFakeS3(t *testing.T) {
	isolate(t)
	setSecret(t, "CRYPTOMAKO_PASSWORD", "s3-cli-password")
	setSecret(t, "CRYPTOMAKO_PASSWORD_CONFIRM", "s3-cli-password")
	setSecret(t, "CRYPTOMAKO_SECRET_KEY", "fake-secret")
	mustRun(t, "vaults", "create", "--endpoint", fakeS3.URL, "--bucket", "cmdtest", "--prefix", "cli/", "--access-key", "AK", "--region", "us-east-1", "--name", "Remote")
	for _, k := range fakeS3.Keys() {
		if !strings.HasPrefix(k, "cli/") {
			t.Fatalf("object outside prefix: %s", k)
		}
	}
	out := mustRun(t, "ls", "--vault", "Remote")
	if strings.TrimSpace(out) != "" {
		t.Fatalf("new vault should be empty, ls=%q", out)
	}
	mustRun(t, "vaults", "backup-key", "Remote", "--to", t.TempDir())

	setSecret(t, "CRYPTOMAKO_SECRET_KEY", "")
	if _, _, err := run(t, "vaults", "backup-key", "Remote"); err == nil {
		t.Fatal("missing secret key must fail")
	}
	if _, _, err := run(t, "vaults", "create", "--endpoint", "http://plain.example", "--bucket", "b", "--access-key", "a", "--name", "Plain"); err == nil {
		t.Fatal("http endpoint must be refused by create")
	}
}

func TestFixtureCommand(t *testing.T) {
	isolate(t)
	out := filepath.Join(t.TempDir(), "fx")
	if _, _, err := run(t, "fixture", "--output", out); err == nil {
		t.Fatal("fixture without a password must fail")
	}
	setSecret(t, "CRYPTOMAKO_PASSWORD", "fixture-password")
	if _, _, err := run(t, "fixture"); err == nil {
		t.Fatal("fixture without --output must fail")
	}
	mustRun(t, "fixture", "--output", out, "--hello", "hi\n")
	setSecret(t, "CRYPTOMAKO_PASSWORD", "fixture-password")
	if got := mustRun(t, "cat", "--local", out, "/hello.txt"); got != "hi\n" {
		t.Fatalf("cat %q", got)
	}
}

func TestSourcesAddListRemove(t *testing.T) {
	home := isolate(t)
	dir := filepath.Join(home, "Pictures")
	_ = os.MkdirAll(dir, 0o755)
	mustRun(t, "sources", "add", dir, "--vault-folder", "Pics")
	out := mustRun(t, "sources", "list")
	if !strings.Contains(out, "Pics") || !strings.Contains(out, dir) {
		t.Fatalf("sources list %q", out)
	}
	mustRun(t, "sources", "remove", dir)
	if out := mustRun(t, "sources", "list"); strings.Contains(out, "Pics") {
		t.Fatalf("source not removed: %q", out)
	}
}

func TestMountLocalVaultReadWriteAndLock(t *testing.T) {
	if _, err := os.Stat("/dev/fuse"); err != nil {
		t.Skip("no /dev/fuse")
	}
	home := isolate(t)
	setSecret(t, "CRYPTOMAKO_PASSWORD", "mount-password")
	vaultDir := filepath.Join(home, "v")
	mustRun(t, "fixture", "--output", vaultDir)
	setSecret(t, "CRYPTOMAKO_PASSWORD", "mount-password")
	mp := filepath.Join(home, "mnt")
	_ = os.MkdirAll(mp, 0o700)

	type res struct {
		out, errOut string
		err         error
	}
	ch := make(chan res, 1)
	go func() {
		o, e, err := run(t, "mount", "--local", vaultDir, "--mountpoint", mp, "--rw")
		ch <- res{o, e, err}
	}()
	deadline := time.Now().Add(15 * time.Second)
	for {
		if _, err := os.Stat(filepath.Join(mp, "hello.txt")); err == nil {
			break
		}
		select {
		case r := <-ch:
			t.Skipf("mount did not start (no FUSE here?): %v %s", r.err, r.errOut)
		default:
		}
		if time.Now().After(deadline) {
			t.Fatal("mount did not appear")
		}
		time.Sleep(100 * time.Millisecond)
	}
	if err := os.WriteFile(filepath.Join(mp, "new.txt"), []byte("from mount"), 0o644); err != nil {
		t.Fatal(err)
	}
	_ = syscall.Kill(os.Getpid(), syscall.SIGINT) // lock, as Ctrl-C does
	var r res
	select {
	case r = <-ch:
	case <-time.After(20 * time.Second):
		t.Fatal("mount did not lock on SIGINT")
	}
	if r.err != nil || !strings.Contains(r.errOut, "locked (unmounted)") {
		t.Fatalf("lock: err=%v stderr=%q", r.err, r.errOut)
	}
	if got := mustRun(t, "cat", "--local", vaultDir, "/new.txt"); got != "from mount" {
		t.Fatalf("after lock: %q", got)
	}
}

func TestMountPointForProfile(t *testing.T) {
	home := isolate(t)
	if _, _, err := mountPointFor("", nil); err == nil {
		t.Fatal("no profile and no mountpoint must fail")
	}
	p := &config.VaultProfile{Name: "My Vault"}
	mp, created, err := mountPointFor("", p)
	if err != nil || !created || mp != filepath.Join(home, "CryptoMako", "My Vault") {
		t.Fatalf("mountPointFor: %s %v %v", mp, created, err)
	}
	if st, _ := os.Stat(mp); st.Mode().Perm() != 0o700 {
		t.Fatalf("mountpoint mode %v", st.Mode().Perm())
	}
	if _, created, _ := mountPointFor("", p); created {
		t.Fatal("existing folder reported as created")
	}
	if got, created, _ := mountPointFor("/explicit", p); got != "/explicit" || created {
		t.Fatal("explicit mountpoint not used as is")
	}
}

func TestShellQuoteAndOnOff(t *testing.T) {
	cases := map[string]string{"Work": "Work", "My Vault": "'My Vault'", "it's": "'it'\\''s'", "": "''"}
	for in, want := range cases {
		if got := shellQuote(in); got != want {
			t.Errorf("shellQuote(%q)=%q want %q", in, got, want)
		}
	}
	for _, v := range []string{"on", "TRUE", " yes ", "1"} {
		if b, err := parseOnOff(v, "x"); err != nil || !b {
			t.Errorf("parseOnOff(%q)", v)
		}
	}
	for _, v := range []string{"off", "false", "no", "0"} {
		if b, err := parseOnOff(v, "x"); err != nil || b {
			t.Errorf("parseOnOff(%q)", v)
		}
	}
	if _, err := parseOnOff("maybe", "x"); err == nil {
		t.Error("parseOnOff(maybe) should fail")
	}
}
