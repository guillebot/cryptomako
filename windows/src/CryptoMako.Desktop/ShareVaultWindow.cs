using CryptoMako.App;
using CryptoMako.Vault;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.UI;
using WinRT.Interop;

namespace CryptoMako.Desktop;

/// <summary>
/// "Share vault…" window: every vault detail as text with a copy button, the share string with a copy button,
/// and a QR code (error correction M). Closes when the vault locks, on Lock All, or when the vault is removed.
/// </summary>
internal sealed class ShareVaultWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly VaultShareDetails _details;
    private readonly bool _wasUnlocked;
    private readonly TextBlock _payloadText;
    private readonly Image _qr;
    private readonly PasswordBox? _passwordEntry;
    private readonly TextBlock _note;
    private bool _closed;

    private ShareVaultWindow(MainViewModel vm, VaultShareDetails details)
    {
        _vm = vm;
        _details = details;
        _wasUnlocked = vm.ControllerFor(details.VaultId)?.IsUnlocked == true;
        Title = $"Share vault — {details.Name}";

        var root = new StackPanel { Spacing = 10, Padding = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "Anyone who sees this window, the share string or the QR code can open the vault and its storage. Share it only with people and devices you trust.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 200, 90, 0)),
        });

        var fields = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var row = 0;
        void AddField(string label, string? value, string? missing = null)
        {
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 };
            Grid.SetRow(l, row);
            var shown = string.IsNullOrEmpty(value) ? (missing ?? "(empty)") : value;
            var v = new TextBox
            {
                Text = shown,
                IsReadOnly = true,
                FontFamily = new FontFamily("Consolas"),
                TextWrapping = TextWrapping.Wrap,
                Opacity = string.IsNullOrEmpty(value) ? 0.6 : 1,
            };
            Grid.SetRow(v, row);
            Grid.SetColumn(v, 1);
            fields.Children.Add(l);
            fields.Children.Add(v);
            if (!string.IsNullOrEmpty(value))
            {
                var copy = CopyButton(() => value);
                Grid.SetRow(copy, row);
                Grid.SetColumn(copy, 2);
                fields.Children.Add(copy);
            }
            row++;
        }

        AddField("Name", details.Name);
        AddField("Endpoint", details.Endpoint);
        AddField("Region", string.IsNullOrEmpty(details.Region) ? VaultSharePayload.DefaultRegion : details.Region);
        AddField("Bucket", details.Bucket);
        AddField("Prefix", details.Prefix, "(bucket root)");
        AddField("Path style", details.PathStyle ? "true" : "false");
        AddField("Access key ID", details.AccessKeyId);
        AddField("Secret key", details.SecretAccessKey, "(not saved on this PC)");
        AddField("Vault password", details.VaultPassword, "(not saved on this PC)");
        root.Children.Add(fields);

        if (!details.HasVaultPassword)
        {
            root.Children.Add(new TextBlock
            {
                Text = "The vault password isn't saved on this PC, so it is left out of the share string. Type it here to include it (it isn't saved):",
                TextWrapping = TextWrapping.Wrap,
            });
            _passwordEntry = new PasswordBox { PlaceholderText = "Vault password (optional)" };
            _passwordEntry.PasswordChanged += (_, _) => RefreshPayload();
            root.Children.Add(_passwordEntry);
        }

        root.Children.Add(new TextBlock { Text = "Share string", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        _payloadText = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        var payloadRow = new Grid { ColumnSpacing = 8 };
        payloadRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        payloadRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var payloadBox = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            Child = _payloadText,
        };
        payloadRow.Children.Add(payloadBox);
        var copyPayload = CopyButton(() => _payloadText.Text);
        Grid.SetColumn(copyPayload, 1);
        payloadRow.Children.Add(copyPayload);
        root.Children.Add(payloadRow);

        _qr = new Image { Width = 260, Height = 260, HorizontalAlignment = HorizontalAlignment.Center };
        root.Children.Add(_qr);

        _note = new TextBlock { FontSize = 12, Opacity = 0.75, Text = "This window closes when the vault locks." };
        root.Children.Add(_note);
        var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        root.Children.Add(close);

        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        RefreshPayload();

        var hwnd = WindowNative.GetWindowHandle(this);
        var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        appWindow.Title = Title;
        appWindow.Resize(new Windows.Graphics.SizeInt32(760, 900));
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath)) appWindow.SetIcon(iconPath);
        }
        catch { /* optional */ }

        _vm.VaultStateChanged += OnVaultStateChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        Closed += (_, _) => OnClosed();
        appWindow.Show();
        Activate();
    }

    /// <summary>Opens the share window for a vault. Call only after ShareAuth succeeded.</summary>
    internal static ShareVaultWindow Show(MainViewModel vm, VaultShareDetails details) => new(vm, details);

    private string CurrentPayload() => _details.ToPayload(_passwordEntry?.Password).Encode();

    private void RefreshPayload()
    {
        try
        {
            var payload = CurrentPayload();
            _payloadText.Text = payload;
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8);
            _ = SetQrAsync(png);
        }
        catch (Exception ex)
        {
            _note.Text = "Couldn't make the QR code: " + ex.Message + " You can still copy the share string.";
        }
    }

    private async Task SetQrAsync(byte[] png)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            if (!_closed) _qr.Source = image;
        }
        catch (Exception ex)
        {
            _note.Text = "Couldn't show the QR code: " + ex.Message;
        }
    }

    private Button CopyButton(Func<string> value)
    {
        var button = new Button { Content = "Copy", VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) =>
        {
            try
            {
                var package = new DataPackage();
                package.SetText(value());
                Clipboard.SetContent(package);
                _note.Text = "Copied.";
            }
            catch (Exception ex) { _note.Text = "Couldn't copy: " + ex.Message; }
        };
        return button;
    }

    private void OnVaultStateChanged(object? sender, VaultController c)
    {
        // The vault locked (manually, Lock All, quit, or lost connection).
        if (c.Id == _details.VaultId && _wasUnlocked && !c.IsUnlocked)
            DispatcherQueue.TryEnqueue(() => { if (!_closed) Close(); });
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.VaultProfiles)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            // Removed vault, or Lock All while nothing of this vault stays unlocked.
            if (_vm.VaultProfiles.All(p => p.Id != _details.VaultId)) Close();
        });
    }

    /// <summary>Lock All / app lock: close even if this vault was already locked when the window opened.</summary>
    internal void CloseForAppLock()
    {
        if (!_closed) Close();
    }

    private void OnClosed()
    {
        _closed = true;
        _vm.VaultStateChanged -= OnVaultStateChanged;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _payloadText.Text = "";
        if (_passwordEntry is not null) _passwordEntry.Password = "";
        _qr.Source = null;
    }
}
