from pathlib import Path

# XAML: name title bar, flush top, reserve caption space
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml")
t = p.read_text(encoding="utf-8")
old = '''  <Grid x:Name="RootGrid" Padding="12">
    <Grid.RowDefinitions>
      <RowDefinition Height="Auto" />
      <RowDefinition Height="Auto" />
      <RowDefinition Height="*" />
    </Grid.RowDefinitions>

    <!-- Top bar: title + status left; connectivity lamps right (no big Explorer/Vault badges). -->
    <Border Grid.Row="0"
            Background="{ThemeResource CardBackgroundFillColorDefaultBrush}"
            CornerRadius="8" Padding="12,8" Margin="0,0,0,8"
            BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="1">
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width="*" />
          <ColumnDefinition Width="Auto" />
        </Grid.ColumnDefinitions>
        <StackPanel Orientation="Vertical" Spacing="2" VerticalAlignment="Center">
          <TextBlock Text="CryptoMako" FontSize="16" FontWeight="SemiBold" />
          <TextBlock x:Name="StatusBarText" Opacity="0.85" Text="locked" TextWrapping="Wrap" />
        </StackPanel>
        <StackPanel Grid.Column="1" Orientation="Horizontal" Spacing="6" VerticalAlignment="Center">'''

new = '''  <!-- Top padding 0 so AppTitleBar reaches the caption area for drag. -->
  <Grid x:Name="RootGrid" Padding="12,0,12,12">
    <Grid.RowDefinitions>
      <RowDefinition Height="Auto" />
      <RowDefinition Height="Auto" />
      <RowDefinition Height="*" />
    </Grid.RowDefinitions>

    <!-- Draggable title bar (SetTitleBar). Lamps stay on the right; no big badges. -->
    <Border x:Name="AppTitleBar" Grid.Row="0"
            Background="{ThemeResource CardBackgroundFillColorDefaultBrush}"
            CornerRadius="0,0,8,8" Padding="12,10" Margin="0,0,0,8"
            MinHeight="48"
            BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="0,0,0,1">
      <!-- Right margin keeps lamps clear of system min/max/close. -->
      <Grid Margin="0,0,120,0">
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width="*" />
          <ColumnDefinition Width="Auto" />
        </Grid.ColumnDefinitions>
        <StackPanel Orientation="Vertical" Spacing="2" VerticalAlignment="Center">
          <TextBlock Text="CryptoMako" FontSize="16" FontWeight="SemiBold" />
          <TextBlock x:Name="StatusBarText" Opacity="0.85" Text="locked" TextWrapping="WrapNoWrap" TextTrimming="CharacterEllipsis" />
        </StackPanel>
        <StackPanel Grid.Column="1" Orientation="Horizontal" Spacing="6" VerticalAlignment="Center">'''

if old not in t:
    raise SystemExit("xaml block missing")
t = t.replace(old, new, 1)
# Fix TextWrapping - WrapNoWrap is wrong, should be NoWrap
t = t.replace('TextWrapping="WrapNoWrap"', 'TextWrapping="NoWrap"', 1)
p.write_text(t, encoding="utf-8", newline="")
print("xaml OK")

# CS: SetTitleBar + transparent caption buttons
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml.cs")
t = p.read_text(encoding="utf-8")
old = '''        InitializeComponent();

        ExtendsContentIntoTitleBar = true;

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Title = "CryptoMako";
        _appWindow.Resize(new Windows.Graphics.SizeInt32(860, 680));
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
                _appWindow.SetIcon(iconPath);
        }
        catch { /* optional */ }'''

new = '''        InitializeComponent();

        // Custom chrome: AppTitleBar is the drag region (window movable by dragging top bar).
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Title = "CryptoMako";
        _appWindow.Resize(new Windows.Graphics.SizeInt32(860, 680));
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
                _appWindow.SetIcon(iconPath);
        }
        catch { /* optional */ }
        try
        {
            // Keep system caption buttons visible over mica / custom title content.
            var tb = _appWindow.TitleBar;
            tb.ExtendsContentIntoTitleBar = true;
            tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            tb.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(32, 128, 128, 128);
            tb.ButtonPressedBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(48, 128, 128, 128);
        }
        catch { /* older builds / non-AppWindow title bar */ }'''

if old not in t:
    raise SystemExit("cs ctor block missing")
t = t.replace(old, new, 1)
p.write_text(t, encoding="utf-8", newline="")
print("cs OK")