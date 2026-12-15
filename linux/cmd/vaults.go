package cmd

import (
	"fmt"
	"path/filepath"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/spf13/cobra"
)

var (
	flagVaultName    string
	flagVaultDefault bool
)

var vaultsCmd = &cobra.Command{
	Use:   "vaults",
	Short: "Manage vault profiles (~/.config/cryptomako/vaults.json; secrets stay in env vars)",
	RunE:  func(cmd *cobra.Command, args []string) error { return vaultsListCmd.RunE(cmd, args) },
}

func loadVaults() (*config.VaultProfiles, error) {
	return config.LoadOrMigrateVaults(config.DefaultVaultsPath(), config.DefaultConfigPath())
}

func saveVaults(v *config.VaultProfiles) error { return v.Save(config.DefaultVaultsPath()) }

var vaultsListCmd = &cobra.Command{
	Use:   "list",
	Short: "List vaults (* = default)",
	RunE: func(cmd *cobra.Command, args []string) error {
		v, err := loadVaults()
		if err != nil {
			return err
		}
		if len(v.Profiles) == 0 {
			fmt.Println("no vaults (add one with: cryptomako vaults add --endpoint … --bucket … --access-key …)")
			return nil
		}
		def := v.Default()
		for _, p := range v.Profiles {
			mark := " "
			if def != nil && def.ID == p.ID {
				mark = "*"
			}
			s := config.SettingsFor(p, config.DefaultConfigPath())
			loc := s.LocalVaultPath
			if !s.IsLocal() {
				loc = fmt.Sprintf("%s/%s · %s", s.Bucket, s.Prefix, s.Endpoint)
			}
			fmt.Printf("%s %s\t%s\tid=%s\tauto-connect %s\tremove when locked %s\tpassword env: %s or %s\n", mark, p.Name, loc, p.ID,
				onOff(p.Settings.AutoReconnect), onOff(p.RemoveFromMacWhenLocked),
				config.VaultEnvName(config.EnvPassword, p), config.EnvPassword)
		}
		return nil
	},
}

var vaultsAddCmd = &cobra.Command{
	Use:   "add",
	Short: "Add a vault profile (uses --endpoint/--region/--bucket/--prefix/--access-key or --local; name defaults to the bucket)",
	RunE: func(cmd *cobra.Command, args []string) error {
		var s config.VaultSettings
		if flagLocal != "" {
			abs, err := filepath.Abs(flagLocal)
			if err != nil {
				return err
			}
			s = config.VaultSettings{StorageMode: "local", LocalVaultPath: abs}
		} else {
			if flagEndpoint == "" || flagBucket == "" || flagAccessKey == "" {
				return fmt.Errorf("need --endpoint, --bucket and --access-key (or --local)")
			}
			s = config.VaultSettings{StorageMode: "s3", Endpoint: flagEndpoint, Region: flagRegion, Bucket: flagBucket, Prefix: flagPrefix, AccessKey: flagAccessKey}
		}
		v, err := loadVaults()
		if err != nil {
			return err
		}
		p, err := v.Add(flagVaultName, s)
		if err != nil {
			return err
		}
		if flagVaultDefault {
			id := p.ID
			v.DefaultVaultID = &id
		}
		name, id := p.Name, p.ID
		if err := saveVaults(v); err != nil {
			return err
		}
		fmt.Printf("added %s (id %s)\n", name, id)
		return nil
	},
}

var vaultsRemoveCmd = &cobra.Command{
	Use:   "remove NAME|ID",
	Short: "Forget a vault profile (nothing is deleted from the bucket)",
	Args:  cobra.ExactArgs(1),
	RunE: func(cmd *cobra.Command, args []string) error {
		v, err := loadVaults()
		if err != nil {
			return err
		}
		p, err := v.Remove(args[0])
		if err != nil {
			return err
		}
		if err := saveVaults(v); err != nil {
			return err
		}
		fmt.Printf("removed %s (the bucket is untouched)\n", p.Name)
		return nil
	},
}

var vaultsRenameCmd = &cobra.Command{
	Use:   "rename NAME|ID NEW-NAME",
	Short: "Rename a vault profile",
	Args:  cobra.ExactArgs(2),
	RunE: func(cmd *cobra.Command, args []string) error {
		v, err := loadVaults()
		if err != nil {
			return err
		}
		if err := v.Rename(args[0], args[1]); err != nil {
			return err
		}
		return saveVaults(v)
	},
}

var vaultsUseCmd = &cobra.Command{
	Use:   "use NAME|ID",
	Short: "Choose the default vault for ls/cat/mount/sync",
	Args:  cobra.ExactArgs(1),
	RunE: func(cmd *cobra.Command, args []string) error {
		v, err := loadVaults()
		if err != nil {
			return err
		}
		if err := v.Use(args[0]); err != nil {
			return err
		}
		return saveVaults(v)
	},
}

func init() {
	vaultsAddCmd.Flags().StringVar(&flagVaultName, "name", "", "Vault name (1–40: letters, digits, spaces, - _ . ( ); default: bucket)")
	vaultsAddCmd.Flags().BoolVar(&flagVaultDefault, "default", false, "Make it the default vault")
	vaultsCmd.AddCommand(vaultsListCmd, vaultsAddCmd, vaultsRemoveCmd, vaultsRenameCmd, vaultsUseCmd)
	Root.AddCommand(vaultsCmd)
}
