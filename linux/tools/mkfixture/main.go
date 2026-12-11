// Command mkfixture writes the golden test vault (fixtures/vault) and its
// random passphrase (fixtures/PASSWORD). It only depends on the vault package,
// so it builds on Windows too (CI windows-audit), unlike the FUSE CLI.
package main

import (
	"flag"
	"fmt"
	"os"
	"path/filepath"

	"github.com/guillebot/cryptomako/linux/internal/vault"
)

func main() {
	out := flag.String("output", "../fixtures/vault", "vault directory to (re)create")
	passFile := flag.String("password-file", "../fixtures/PASSWORD", "where to write the passphrase (mode 600)")
	flag.Parse()
	if err := run(*out, *passFile); err != nil {
		fmt.Fprintln(os.Stderr, "mkfixture:", err)
		os.Exit(1)
	}
}

func run(out, passFile string) error {
	pass, err := vault.RandomFixturePassphrase()
	if err != nil {
		return err
	}
	if err := os.RemoveAll(out); err != nil {
		return err
	}
	if err := os.MkdirAll(filepath.Dir(passFile), 0o755); err != nil {
		return err
	}
	if err := os.WriteFile(passFile, []byte(pass), 0o600); err != nil {
		return err
	}
	if err := vault.CreateGoldenFixture(out, pass); err != nil {
		return err
	}
	fmt.Fprintf(os.Stderr, "wrote golden vault at %s (passphrase in %s)\n", out, passFile)
	return nil
}
