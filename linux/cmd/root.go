package cmd

import (
	"fmt"
	"os"
	"path/filepath"

	"github.com/guillebot/cryptomako/linux/internal/config"

	"github.com/spf13/cobra"
)

// Root is the cryptomako CLI entry.
var Root = &cobra.Command{
	Use:   "cryptomako",
	Short: "Unlock, browse, and FUSE-mount Cryptomator format-8 vaults",
	Long: `CryptoMako Linux CLI: point at an S3-compatible bucket (HTTPS / SigV4),
unlock a Cryptomator format-8 vault, and work with cleartext names locally.
Ciphertext never leaves the object store unencrypted; remote put/delete fail closed.`,
	SilenceUsage:  true,
	SilenceErrors: true,
}

// Shared connection flags (non-secrets). Secrets come from env only.
var (
	flagEndpoint     string
	flagRegion       string
	flagBucket       string
	flagPrefix       string
	flagAccessKey    string
	flagConfig       string
	flagLocal        string
	flagPasswordEnv  string
	flagSecretKeyEnv string
	flagVault        string
)

func init() {
	pf := Root.PersistentFlags()
	pf.StringVar(&flagEndpoint, "endpoint", "", "S3 API URL (no bucket in path; HTTPS)")
	pf.StringVar(&flagRegion, "region", "", "AWS region (MinIO: us-east-1)")
	pf.StringVar(&flagBucket, "bucket", "", "Bucket name")
	pf.StringVar(&flagPrefix, "prefix", "", "Vault prefix inside the bucket")
	pf.StringVar(&flagAccessKey, "access-key", "", "Access key id")
	pf.StringVar(&flagConfig, "config", "", "JSON config path (default XDG ~/.config/cryptomako/config.json)")
	pf.StringVar(&flagLocal, "local", "", "Unlock a vault directory on disk instead of S3")
	pf.StringVar(&flagPasswordEnv, "password-env", "CRYPTOMAKO_PASSWORD", "Env var holding the vault password")
	pf.StringVar(&flagSecretKeyEnv, "secret-key-env", "CRYPTOMAKO_SECRET_KEY", "Env var holding the S3 secret key")
	pf.StringVar(&flagVault, "vault", "", "Vault profile name or id (see `cryptomako vaults list`); default: the default vault")

	Root.AddCommand(unlockCmd, lsCmd, catCmd)
}

// resolveConnection builds the connection from a vault profile (--vault, or
// the default vault when no explicit connection flags are given), else from
// flags + config.json as the single-vault CLI did.
func resolveConnection() (config.Config, error) {
	req, err := connectionRequest()
	if err != nil {
		return config.Config{}, err
	}
	return config.Resolve(req)
}

func connectionRequest() (config.Request, error) {
	flagsReq := config.Request{
		LocalPath:    flagLocal,
		ConfigPath:   flagConfig,
		Endpoint:     flagEndpoint,
		Region:       flagRegion,
		Bucket:       flagBucket,
		Prefix:       flagPrefix,
		AccessKey:    flagAccessKey,
		PasswordEnv:  flagPasswordEnv,
		SecretKeyEnv: flagSecretKeyEnv,
	}
	explicit := flagLocal != "" || flagConfig != "" || flagEndpoint != ""
	if explicit && flagVault == "" {
		return flagsReq, nil
	}
	store, err := config.LoadOrMigrateVaults(config.DefaultVaultsPath(), config.DefaultConfigPath())
	if err != nil {
		return config.Request{}, err
	}
	var p *config.VaultProfile
	if flagVault != "" {
		if p, err = store.Find(flagVault); err != nil {
			return config.Request{}, err
		}
	} else if p = store.Default(); p == nil {
		return flagsReq, nil
	}
	s := config.SettingsFor(*p, config.DefaultConfigPath())
	req := config.Request{
		PasswordEnv:  config.VaultEnvVar(flagPasswordEnv, *p),
		SecretKeyEnv: config.VaultEnvVar(flagSecretKeyEnv, *p),
	}
	if s.IsLocal() {
		req.LocalPath = s.LocalVaultPath
		return req, nil
	}
	// Profile values only (never merged with config.json), flags override.
	req.ConfigPath = filepath.Join(os.TempDir(), "cryptomako-no-config.json")
	req.Endpoint = firstSet(flagEndpoint, s.Endpoint)
	req.Region = firstSet(flagRegion, s.Region)
	req.Bucket = firstSet(flagBucket, s.Bucket)
	req.Prefix = firstSet(flagPrefix, s.Prefix)
	req.AccessKey = firstSet(flagAccessKey, s.AccessKey)
	return req, nil
}

func firstSet(a, b string) string {
	if a != "" {
		return a
	}
	return b
}

// Execute runs the root command.
func Execute() error {
	if err := Root.Execute(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		return err
	}
	return nil
}
