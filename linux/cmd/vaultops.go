package cmd

import (
	"bufio"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/s3"
	"github.com/guillebot/cryptomako/linux/internal/vault"
	"github.com/spf13/cobra"
	"golang.org/x/term"
)

var (
	flagConfirmEnv       string
	flagAutoConnect      string
	flagRemoveWhenLocked string
	flagBackupTo         string
)

// settingsFromFlags reads the connection flags of vaults add/create.
func settingsFromFlags() (config.VaultSettings, error) {
	if flagLocal != "" {
		abs, err := filepath.Abs(flagLocal)
		if err != nil {
			return config.VaultSettings{}, err
		}
		return config.VaultSettings{StorageMode: "local", LocalVaultPath: abs}, nil
	}
	if flagEndpoint == "" || flagBucket == "" || flagAccessKey == "" {
		return config.VaultSettings{}, fmt.Errorf("need --endpoint, --bucket and --access-key (access key ID), or --local DIR")
	}
	region := flagRegion
	if region == "" {
		region = "us-east-1"
	}
	return config.VaultSettings{StorageMode: "s3", Endpoint: flagEndpoint, Region: region, Bucket: flagBucket,
		Prefix: flagPrefix, AccessKey: flagAccessKey}, nil
}

// storeConfig is the connection without a vault password (probe, create, key backup).
func storeConfig(s config.VaultSettings, secretKeyEnv string) (config.Config, error) {
	if s.IsLocal() {
		return config.Config{LocalRoot: s.LocalVaultPath, Region: "local", Bucket: "local", AccessKey: "local", PathStyle: true}, nil
	}
	if !strings.HasPrefix(strings.ToLower(s.Endpoint), "https://") {
		return config.Config{}, fmt.Errorf("endpoint must be HTTPS (got %q)", s.Endpoint)
	}
	secret := os.Getenv(secretKeyEnv)
	if secret == "" && secretKeyEnv != config.EnvSecretKey {
		secret = os.Getenv(config.EnvSecretKey)
	}
	if secret == "" {
		return config.Config{}, fmt.Errorf("missing env %s (S3 secret access key)", secretKeyEnv)
	}
	return config.Config{Endpoint: s.Endpoint, Region: s.Region, Bucket: s.Bucket, Prefix: s.Prefix,
		AccessKey: s.AccessKey, SecretKey: secret, PathStyle: true}, nil
}

func parseOnOff(v, flag string) (bool, error) {
	switch strings.ToLower(strings.TrimSpace(v)) {
	case "on", "true", "yes", "1":
		return true, nil
	case "off", "false", "no", "0":
		return false, nil
	}
	return false, fmt.Errorf("--%s takes on or off (got %q)", flag, v)
}

// readSecretLine prompts on the terminal without echo.
func readSecretLine(prompt string) (string, error) {
	fd := int(os.Stdin.Fd())
	if !term.IsTerminal(fd) {
		return "", fmt.Errorf("not a terminal")
	}
	fmt.Fprint(os.Stderr, prompt)
	b, err := term.ReadPassword(fd)
	fmt.Fprintln(os.Stderr)
	return string(b), err
}

var vaultsCreateCmd = &cobra.Command{
	Use:   "create",
	Short: "Create a new empty vault (S3 prefix or --local DIR) and add it as a profile",
	Long: `Create New Vault, as in the macOS and Windows apps.

The location must be empty: CryptoMako refuses if vault files already exist there.
Before writing anything it checks that the access key can write and delete
(a small .cryptomako-write-check-<id> object is put and removed).

Password: from --password-env (default CRYPTOMAKO_PASSWORD), at least 8 characters.
Confirm it with --confirm-env (default CRYPTOMAKO_PASSWORD_CONFIRM) or type it again
at the prompt. The password can't be recovered: if it's lost, the files are lost.
Run "cryptomako vaults backup-key" afterwards and keep the password in a password manager.`,
	RunE: func(cmd *cobra.Command, args []string) error {
		s, err := settingsFromFlags()
		if err != nil {
			return err
		}
		password := os.Getenv(flagPasswordEnv)
		if password == "" {
			if password, err = readSecretLine("New vault password: "); err != nil {
				return fmt.Errorf("missing env %s (vault password)", flagPasswordEnv)
			}
		}
		confirm := os.Getenv(flagConfirmEnv)
		if confirm == "" {
			if confirm, err = readSecretLine("Type the password again: "); err != nil {
				return fmt.Errorf("missing env %s (type the password twice)", flagConfirmEnv)
			}
		}
		v, err := loadVaults()
		if err != nil {
			return err
		}
		name := flagVaultName
		if name == "" {
			name = config.SuggestVaultName(s, vaultNames(v))
		}
		if p := config.VaultNameProblem(name, vaultNames(v)); p != "" {
			return fmt.Errorf("%s", p)
		}
		if s.IsLocal() {
			if err := os.MkdirAll(s.LocalVaultPath, 0o755); err != nil {
				return err
			}
		}
		cfg, err := storeConfig(s, flagSecretKeyEnv)
		if err != nil {
			return err
		}
		store, err := vault.OpenStore(cfg)
		if err != nil {
			return err
		}
		session, err := vault.CreateVault(store, cfg, password, confirm, s.Bucket)
		if err != nil {
			return err
		}
		_ = session.Close()
		p, err := v.Add(name, s)
		if err != nil {
			return err
		}
		if flagAutoConnect != "" {
			on, err := parseOnOff(flagAutoConnect, "auto-connect")
			if err != nil {
				return err
			}
			p.Settings.AutoReconnect = on
		}
		if flagRemoveWhenLocked != "" {
			on, err := parseOnOff(flagRemoveWhenLocked, "remove-when-locked")
			if err != nil {
				return err
			}
			p.RemoveFromMacWhenLocked = on
		}
		if flagVaultDefault || len(v.Profiles) == 1 {
			id := p.ID
			v.DefaultVaultID = &id
		}
		pname, pid := p.Name, p.ID
		if err := saveVaults(v); err != nil {
			return err
		}
		where := s.LocalVaultPath
		if !s.IsLocal() {
			where = s.Bucket + "/" + s.Prefix
		}
		fmt.Printf("created vault %s at %s (id %s)\n", pname, where, pid)
		fmt.Println("The password can't be recovered. Keep it in a password manager and run: cryptomako vaults backup-key --vault " + shellQuote(pname))
		return nil
	},
}

var vaultsBackupKeyCmd = &cobra.Command{
	Use:   "backup-key [NAME|ID]",
	Short: "Back Up Vault Key: copy masterkey.cryptomator + vault.cryptomator to a dated folder (works while locked)",
	Args:  cobra.MaximumNArgs(1),
	RunE: func(cmd *cobra.Command, args []string) error {
		v, err := loadVaults()
		if err != nil {
			return err
		}
		var p *config.VaultProfile
		switch {
		case len(args) == 1:
			p, err = v.Find(args[0])
		case flagVault != "":
			p, err = v.Find(flagVault)
		default:
			p = v.Default()
			if p == nil {
				err = fmt.Errorf("no vaults (add one first)")
			}
		}
		if err != nil {
			return err
		}
		s := config.SettingsFor(*p, config.DefaultConfigPath())
		cfg, err := storeConfig(s, config.VaultEnvVar(flagSecretKeyEnv, *p))
		if err != nil {
			return err
		}
		store, err := vault.OpenStore(cfg)
		if err != nil {
			return err
		}
		dest := flagBackupTo
		if dest == "" {
			if home, err := os.UserHomeDir(); err == nil {
				dest = home
			} else {
				dest = "."
			}
		}
		dir, err := vault.BackUpVaultKey(store, p.Name, dest, time.Now())
		if err != nil {
			return fmt.Errorf("%s", s3.Explain(err, s.Bucket))
		}
		fmt.Printf("vault key of %s saved to %s\n", p.Name, dir)
		fmt.Println("Both files are still protected by the vault password. Keep the folder somewhere safe, away from the vault.")
		return nil
	},
}

var vaultsSetCmd = &cobra.Command{
	Use:   "set NAME|ID",
	Short: "Per-vault options: --auto-connect on|off, --remove-when-locked on|off",
	Args:  cobra.ExactArgs(1),
	RunE: func(cmd *cobra.Command, args []string) error {
		if flagAutoConnect == "" && flagRemoveWhenLocked == "" {
			return fmt.Errorf("nothing to set (use --auto-connect on|off and/or --remove-when-locked on|off)")
		}
		v, err := loadVaults()
		if err != nil {
			return err
		}
		p, err := v.Find(args[0])
		if err != nil {
			return err
		}
		if flagAutoConnect != "" {
			on, err := parseOnOff(flagAutoConnect, "auto-connect")
			if err != nil {
				return err
			}
			p.Settings.AutoReconnect = on
		}
		if flagRemoveWhenLocked != "" {
			on, err := parseOnOff(flagRemoveWhenLocked, "remove-when-locked")
			if err != nil {
				return err
			}
			p.RemoveFromMacWhenLocked = on
		}
		line := fmt.Sprintf("%s: auto-connect %s, remove when locked %s", p.Name, onOff(p.Settings.AutoReconnect), onOff(p.RemoveFromMacWhenLocked))
		if err := saveVaults(v); err != nil {
			return err
		}
		fmt.Println(line)
		return nil
	},
}

func vaultNames(v *config.VaultProfiles) []string {
	out := make([]string, 0, len(v.Profiles))
	for _, p := range v.Profiles {
		out = append(out, p.Name)
	}
	return out
}

func onOff(b bool) string {
	if b {
		return "on"
	}
	return "off"
}

func shellQuote(s string) string {
	if s != "" && !strings.ContainsAny(s, " '\"\\$`!*?()[]{}<>|&;#~") {
		return s
	}
	return "'" + strings.ReplaceAll(s, "'", "'\\''") + "'"
}

// askLine reads one answer from the terminal (lower-cased, trimmed).
func askLine(prompt string) (string, bool) {
	if !term.IsTerminal(int(os.Stdin.Fd())) {
		return "", false
	}
	fmt.Fprint(os.Stderr, prompt)
	line, err := bufio.NewReader(os.Stdin).ReadString('\n')
	if err != nil {
		return "", false
	}
	return strings.ToLower(strings.TrimSpace(line)), true
}

func init() {
	vaultsCreateCmd.Flags().StringVar(&flagVaultName, "name", "", "Vault name (default: the bucket or folder name)")
	vaultsCreateCmd.Flags().BoolVar(&flagVaultDefault, "default", false, "Make it the default vault")
	vaultsCreateCmd.Flags().StringVar(&flagConfirmEnv, "confirm-env", "CRYPTOMAKO_PASSWORD_CONFIRM", "Env var holding the password again (else prompt)")
	vaultsCreateCmd.Flags().StringVar(&flagAutoConnect, "auto-connect", "", "on|off: mount automatically with \"cryptomako mount --auto\"")
	vaultsCreateCmd.Flags().StringVar(&flagRemoveWhenLocked, "remove-when-locked", "", "on|off: wipe local copies when the vault is unmounted")
	vaultsBackupKeyCmd.Flags().StringVar(&flagBackupTo, "to", "", "Folder to create the backup in (default: home)")
	vaultsSetCmd.Flags().StringVar(&flagAutoConnect, "auto-connect", "", "on|off: mount automatically with \"cryptomako mount --auto\" and retry until the storage is reachable")
	vaultsSetCmd.Flags().StringVar(&flagRemoveWhenLocked, "remove-when-locked", "", "on|off: on unmount, wait for uploads, then remove the mount folder and wipe cached data (vaults.json key removeFromMacWhenLocked)")
	vaultsCmd.AddCommand(vaultsCreateCmd, vaultsBackupKeyCmd, vaultsSetCmd)
}
