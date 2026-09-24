from pathlib import Path
import re

def read(p):
    return Path(p).read_text(encoding="utf-8")

def write(p, t):
    # Preserve whatever newline style the file already uses.
    Path(p).write_text(t, encoding="utf-8", newline="")

# ========== CloudFilesProvider ==========
p = r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.CfApi\CloudFilesProvider.cs"
t = read(p)
nl = "\r\n" if "\r\n" in t else "\n"

if "_placeholderListCache" not in t:
    old = "    private CF_CALLBACK_REGISTRATION[]? _callbackTable;"
    new = old + nl + (
        "    // Short-lived ListNodes cache so concurrent/rapid FETCH_PLACEHOLDERS do not stampede S3." + nl +
        "    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Utc, IReadOnlyList<CloudFilesPlaceholder> Items)> _placeholderListCache = new(StringComparer.OrdinalIgnoreCase);" + nl +
        "    private static readonly TimeSpan PlaceholderListCacheTtl = TimeSpan.FromSeconds(5);"
    )
    if old not in t:
        raise SystemExit("callback table missing")
    t = t.replace(old, new, 1)

# Replace TryListImmediatePlaceholders (bool overload)
pat = re.compile(
    r"    public static bool TryListImmediatePlaceholders\(\s*"
    r"VaultSession\? session,\s*"
    r"string\? directoryCleartextPath,\s*"
    r"out IReadOnlyList<CloudFilesPlaceholder> placeholders,\s*"
    r"string\? pattern = null\)\s*"
    r"\{.*?^\    \}",
    re.M | re.S,
)
m = pat.search(t)
if not m:
    raise SystemExit("TryListImmediatePlaceholders not found")
new_list = f'''    public static bool TryListImmediatePlaceholders(
        VaultSession? session,
        string? directoryCleartextPath,
        out IReadOnlyList<CloudFilesPlaceholder> placeholders,
        string? pattern = null)
    {{
        placeholders = Array.Empty<CloudFilesPlaceholder>();
        if (session is null || string.IsNullOrWhiteSpace(directoryCleartextPath))
            return false;
        try
        {{
            var parent = NormalizeVaultCleartextPath(directoryCleartextPath);
            var cacheKey = parent + "\\0" + (pattern ?? "*");
            if (_placeholderListCache.TryGetValue(cacheKey, out var hit)
                && DateTime.UtcNow - hit.Utc < PlaceholderListCacheTtl)
            {{
                placeholders = hit.Items;
                return true;
            }}

            // Offload await continuations off the CfAPI callback thread when callers use GetResult.
            var nodes = Task.Run(
                    () => session.ListNodesAsync(parent).ConfigureAwait(false).GetAwaiter().GetResult())
                .GetAwaiter().GetResult();
            placeholders = BuildImmediateChildPlaceholdersFromNodes(parent, nodes, pattern);
            _placeholderListCache[cacheKey] = (DateTime.UtcNow, placeholders);
            return true;
        }}
        catch
        {{
            placeholders = Array.Empty<CloudFilesPlaceholder>();
            return false;
        }}
    }}'''
# Fix escaped null in f-string - we want C# "\0"
new_list = new_list.replace('parent + "\\\\0" +', 'parent + "\\0" +')
new_list = new_list.replace("\n", nl)
t = t[:m.start()] + new_list + t[m.end():]

# Replace OnFetchPlaceholders and insert helpers after it
pat2 = re.compile(
    r"    private static void OnFetchPlaceholders\(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters\)\s*"
    r"\{.*?^\    \}",
    re.M | re.S,
)
m2 = pat2.search(t)
if not m2:
    raise SystemExit("OnFetchPlaceholders not found")
new_fetch = f'''    private static void OnFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {{
        var provider = FromContext(info);
        var pattern = parameters.FetchPlaceholders.Pattern;
        // Sync-root FileIdentity is often the provider Context / SyncRootId ("CryptoMako!SID!account"),
        // not a vault path. ResolveVaultPathFromCallback must reject that or we would seed wrongly.
        var dirPath = provider?.ResolveVaultPathFromCallback(info) ?? "/";

        // Fast path: when the directory already has children on disk, ACK immediately without an
        // S3 ListNodes round-trip. Explorer right-click / property / verb queries re-enter FETCH
        // and used to block the shell for seconds waiting on network I/O before TRANSFER ACK.
        var alreadyPopulated = provider is not null && DirectoryHasLocalChildren(provider, dirPath);

        try
        {{
            if (!alreadyPopulated
                && provider?.Session is not null
                && provider.GetStatus().Registered
                && TryListImmediatePlaceholders(provider.Session, dirPath, out var children, pattern)
                && children.Count > 0)
            {{
                try {{ _ = provider.CreatePlaceholders(children); }}
                catch
                {{
                    // Soft: ACK still succeeds so Explorer retries; ACCESS_DENIED poisons the dir.
                }}
            }}
        }}
        catch
        {{
            /* soft — still ACK empty keep-on-demand below */
        }}

        TransferPlaceholders(
            info,
            Array.Empty<CloudFilesPlaceholder>(),
            success: true,
            disableOnDemand: false);
    }}

    /// <summary>
    /// True when the sync-root directory for <paramref name="vaultDirPath"/> already has any
    /// filesystem entries (placeholders or hydrated). Used to skip S3 on re-FETCH.
    /// </summary>
    private static bool DirectoryHasLocalChildren(CloudFilesProvider provider, string vaultDirPath)
    {{
        try
        {{
            var fs = TryMapVaultCleartextToFsPath(provider.SyncRootPath, vaultDirPath);
            if (fs is null || !Directory.Exists(fs))
                return false;
            using var e = Directory.EnumerateFileSystemEntries(fs).GetEnumerator();
            return e.MoveNext();
        }}
        catch
        {{
            return false;
        }}
    }}

    /// <summary>Maps vault cleartext ("/" or "/Backups/MONSTER") to an absolute sync-root path.</summary>
    public static string? TryMapVaultCleartextToFsPath(string syncRootPath, string? vaultCleartextPath)
    {{
        if (string.IsNullOrWhiteSpace(syncRootPath))
            return null;
        var root = Path.GetFullPath(syncRootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(vaultCleartextPath) || vaultCleartextPath == "/")
            return root;
        var rel = vaultCleartextPath.Replace('\\\\', '/').Trim().TrimStart('/');
        if (string.IsNullOrEmpty(rel) || rel.Contains("..", StringComparison.Ordinal))
            return null;
        return Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
    }}'''
# fix char escape for Replace('\\', '/')
new_fetch = new_fetch.replace("Replace('\\\\\\\\', '/')", "Replace('\\\\', '/')")
new_fetch = new_fetch.replace("\n", nl)
t = t[:m2.start()] + new_fetch + t[m2.end():]
write(p, t)
print("CloudFilesProvider OK lines", len(t.splitlines()))

# ========== Top chrome XAML ==========
p = r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml"
t = read(p)
nl = "\r\n" if "\r\n" in t else "\n"
old = '''    <Border Grid.Row="0"
            Background="{ThemeResource CardBackgroundFillColorDefaultBrush}"
            CornerRadius="8" Padding="12,8" Margin="0,0,0,8"
            BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="1">
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width="*" />
          <ColumnDefinition Width="Auto" />
        </Grid.ColumnDefinitions>
        <StackPanel Orientation="Horizontal" Spacing="6" VerticalAlignment="Center">
          <TextBlock Text="DNS" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="DNS resolve of S3 endpoint host" />
          <Ellipse x:Name="LampDns" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="TCP" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="TCP connect to S3 endpoint port" />
          <Ellipse x:Name="LampTcp" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="HTTPS" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="HTTPS / TLS to S3 endpoint" />
          <Ellipse x:Name="LampHttps" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="S3 list" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="ListObjects on vault prefix (encrypted Cryptomator names)" />
          <Ellipse x:Name="LampList" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="Unlocked" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="Vault unlocked - can list cleartext / plaintext names" />
          <Ellipse x:Name="LampUnlocked" Width="12" Height="12" Fill="Gray" />
        </StackPanel>
        <StackPanel Grid.Column="1" Orientation="Horizontal" Spacing="8" VerticalAlignment="Center">
          <Button x:Name="ExplorerBadge" Padding="8,4" CornerRadius="6"
                  Click="OnExplorerBadgeClick" VerticalAlignment="Center"
                  Background="{ThemeResource SubtleFillColorSecondaryBrush}"
                  ToolTipService.ToolTip="Soft CfAPI Explorer viewer (secondary to vault lock state)">
            <TextBlock x:Name="ExplorerBadgeText" Text="Explorer: off" FontSize="12" />
          </Button>
          <Border x:Name="VaultBadge" Padding="14,8" CornerRadius="8" MinWidth="168"
                  Background="#FF6B7280" VerticalAlignment="Center"
                  ToolTipService.ToolTip="Vault connection - primary lock / unlock status">
            <TextBlock x:Name="VaultStateText" FontWeight="Bold" FontSize="16"
                       Foreground="White" VerticalAlignment="Center" HorizontalAlignment="Center"
                       Text="Vault: Locked" />
          </Border>
        </StackPanel>
      </Grid>
    </Border>

    <TextBlock Grid.Row="1" x:Name="StatusBarText" Margin="0,0,0,8" Opacity="0.85" Text="locked" />'''

new = '''    <!-- Top bar: title + status left; connectivity lamps right (no big Explorer/Vault badges). -->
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
        <StackPanel Grid.Column="1" Orientation="Horizontal" Spacing="6" VerticalAlignment="Center">
          <TextBlock Text="DNS" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="DNS resolve of S3 endpoint host" />
          <Ellipse x:Name="LampDns" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="TCP" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="TCP connect to S3 endpoint port" />
          <Ellipse x:Name="LampTcp" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="HTTPS" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="HTTPS / TLS to S3 endpoint" />
          <Ellipse x:Name="LampHttps" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="S3" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="ListObjects on vault prefix (encrypted Cryptomator names)" />
          <Ellipse x:Name="LampList" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="Unlocked" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="Vault unlocked - can list cleartext / plaintext names" />
          <Ellipse x:Name="LampUnlocked" Width="12" Height="12" Fill="Gray" />
          <TextBlock Text="Explorer" Opacity="0.7" VerticalAlignment="Center"
                     ToolTipService.ToolTip="Soft CfAPI Explorer sync-root connected" />
          <Ellipse x:Name="LampExplorer" Width="12" Height="12" Fill="Gray" />
        </StackPanel>
      </Grid>
    </Border>

    <!-- Spacer row kept for layout stability (status lives in top bar now). -->
    <Border Grid.Row="1" Height="0" Margin="0" />'''

if old not in t:
    # try with flexible whitespace
    raise SystemExit("top chrome block not found exactly")
t = t.replace(old, new, 1)
write(p, t)
print("Top chrome XAML OK")