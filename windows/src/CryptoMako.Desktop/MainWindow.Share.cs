using CryptoMako.App;
using CryptoMako.Vault;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace CryptoMako.Desktop;

/// <summary>"Share vault…" (Windows Hello / account password first) and "Import vault…" (pasted share string).</summary>
public sealed partial class MainWindow
{
    private readonly List<ShareVaultWindow> _shareWindows = new();
    private readonly HashSet<string> _shareUnlockedSeen = new();
    private bool _shareLockWatchHooked;

    private void HookShareLockWatch()
    {
        if (_shareLockWatchHooked) return;
        _shareLockWatchHooked = true;
        foreach (var c in _vm.Controllers) if (c.IsUnlocked) _shareUnlockedSeen.Add(c.Id);
        _vm.VaultStateChanged += (_, c) => DispatcherQueue.TryEnqueue(() =>
        {
            if (c.IsUnlocked) { _shareUnlockedSeen.Add(c.Id); return; }
            // A vault that was unlocked just locked: treat it as a lock of the app for share windows of
            // vaults that were already locked when shared.
            if (_shareUnlockedSeen.Remove(c.Id)) CloseShareWindows();
        });
    }

    internal void CloseShareWindows()
    {
        foreach (var w in _shareWindows.ToList()) w.CloseForAppLock();
    }

    private async void OnShareVault(object sender, RoutedEventArgs e)
    {
        if (_vm.ActiveVault is not { } active) { UiNote("No vault yet."); return; }
        HookShareLockWatch();
        try
        {
            var auth = await ShareAuth.VerifyAsync(WindowNative.GetWindowHandle(this), active.Name);
            if (auth.Outcome != ShareAuth.Outcome.Verified)
            {
                if (auth.Message is not null) UiNote(auth.Message);
                return; // no auth, no window
            }
            var details = _vm.GetShareDetails(active.Id);
            var window = ShareVaultWindow.Show(_vm, details);
            _shareWindows.Add(window);
            window.Closed += (_, _) => _shareWindows.Remove(window);
        }
        catch (Exception ex) { UiNote(ex.Message); }
    }

    private async void OnImportVault(object sender, RoutedEventArgs e)
    {
        try
        {
            var input = new TextBox
            {
                PlaceholderText = "cryptomako-vault:1:…",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 120,
                Width = 460,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Firebrick), MaxWidth = 460 };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = "Paste the share string from another CryptoMako app. A new vault is added; existing vaults aren't changed.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 460,
            });
            panel.Children.Add(input);
            panel.Children.Add(error);
            var dialog = new ContentDialog
            {
                Title = "Import vault",
                Content = panel,
                PrimaryButtonText = "Import",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot,
            };
            VaultProfile? imported = null;
            dialog.PrimaryButtonClick += async (d, args) =>
            {
                var deferral = args.GetDeferral();
                d.IsPrimaryButtonEnabled = false;
                error.Text = "Checking the vault…";
                try
                {
                    imported = await _vm.ImportVaultAsync(input.Text);
                    input.Text = "";
                }
                catch (Exception ex)
                {
                    error.Text = ex is VaultSharePayload.ShareFormatException or InvalidOperationException
                        ? ex.Message
                        : "Couldn't import this share string: " + ex.Message;
                    args.Cancel = true;
                }
                finally
                {
                    d.IsPrimaryButtonEnabled = true;
                    deferral.Complete();
                }
            };
            await dialog.ShowAsync();
            if (imported is not null)
            {
                await _vm.SelectVaultAsync(imported.Id);
                LoadFromVm();
                UiNote($"Imported vault \"{imported.Name}\".");
            }
        }
        catch (Exception ex) { VmLog(ex); }
    }
}
