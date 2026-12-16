using CryptoMako.CfApi;
using CryptoMako.App;
using CryptoMako.S3;
using CryptoMako.Vault;

return await MainAsync(args);

static async Task<int> MainAsync(string[] args)
{
    if (args.Length == 0 || args[0] is "-h" or "--help")
    {
        PrintHelp();
        return args.Length == 0 ? 2 : 0;
    }

    try
    {
        return args[0] switch
        {
            "unlock" => await CmdUnlockAsync(ParseOpts(args.AsSpan(1))),
            "ls" => await CmdLsAsync(ParseOpts(args.AsSpan(1))),
            "cat" => await CmdCatAsync(ParseOpts(args.AsSpan(1))),
            "get" => await CmdGetAsync(ParseOpts(args.AsSpan(1))),
            "stat" => await CmdStatAsync(ParseOpts(args.AsSpan(1))),
            "sync" => await CmdSyncAsync(ParseOpts(args.AsSpan(1))),
            "delete" => await CmdDeleteAsync(ParseOpts(args.AsSpan(1))),
            "rename" => await CmdRenameAsync(ParseOpts(args.AsSpan(1))),
            "mkdir" => await CmdMkdirAsync(ParseOpts(args.AsSpan(1))),
            "put" => await CmdPutAsync(ParseOpts(args.AsSpan(1))),
            "cfapi" => CmdCfApi(args.AsSpan(1)),
            "cred" => CmdCred(args.AsSpan(1)),
            "vaults" => CmdVaults(args.AsSpan(1)),
            _ => Fail(2, $"unknown command: {args[0]}"),
        };
    }
    catch (Exception ex) when (ex is not OutOfMemoryException)
    {
        return Fail(1, Sanitize(ex.Message));
    }
}

static async Task<int> CmdUnlockAsync(Opts o)
{
    await using var session = await OpenSessionAsync(o);
    Console.WriteLine($"format={session.Metadata.Format}");
    Console.WriteLine($"cipherCombo={session.Metadata.CipherCombo}");
    Console.WriteLine($"shorteningThreshold={session.Metadata.ShorteningThreshold}");
    Console.WriteLine($"root={session.RootPath}");
    if (!string.IsNullOrEmpty(session.Prefix))
        Console.WriteLine($"prefix={session.Prefix}");
    return 0;
}

static async Task<int> CmdLsAsync(Opts o)
{
    await using var session = await OpenSessionAsync(o);
    foreach (var e in await session.ListAsync(o.Path, o.Recursive))
        Console.WriteLine(e);
    return 0;
}

static async Task<int> CmdCatAsync(Opts o)
{
    if (o.PositionalPath is null) return Fail(2, "cat requires a cleartext path");
    await using var session = await OpenSessionAsync(o);
    var bytes = await session.CatAsync(o.PositionalPath);
    await Console.OpenStandardOutput().WriteAsync(bytes);
    return 0;
}

static async Task<int> CmdGetAsync(Opts o)
{
    if (o.PositionalPath is null) return Fail(2, "get requires a cleartext path");
    if (o.Output is null) return Fail(2, "get requires --output FILE");
    await using var session = await OpenSessionAsync(o);
    await session.GetAsync(o.PositionalPath, o.Output);
    Console.Error.WriteLine($"wrote {Path.GetFullPath(o.Output)}");
    return 0;
}

static async Task<int> CmdStatAsync(Opts o)
{
    if (o.PositionalPath is null) return Fail(2, "stat requires a cleartext path");
    await using var session = await OpenSessionAsync(o);
    var node = await session.StatAsync(o.PositionalPath);
    Console.WriteLine($"name={node.CleartextName}");
    Console.WriteLine($"kind={node.Kind.ToString().ToLowerInvariant()}");
    if (node.Size is long size)
        Console.WriteLine($"ciphertext-bytes={size}");
    if (!string.IsNullOrEmpty(node.ETag))
        Console.WriteLine($"etag={node.ETag}");
    Console.WriteLine($"ciphertext-key={node.CiphertextKey}");
    if (node.DirId is not null)
        Console.WriteLine($"dirId={node.DirId}");
    return 0;
}

static async Task<int> CmdSyncAsync(Opts o)
{
    if (o.Source is null) return Fail(2, "sync requires --source DIR");
    if (o.VaultFolder is null) return Fail(2, "sync requires --vault-folder NAME");
    await using var session = await OpenSessionAsync(o);
    var prefs = LoadAppPreferences(o);
    var excludes = new BackupSyncExcludes();
    var statePath = o.SyncStatePath
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CryptoMako",
            "backup-sync-state.json");
    var engine = new BackupSyncEngine();
    var progress = new Progress<string>(p => Console.Error.WriteLine(p));
    var result = await engine.SyncAsync(
        session,
        o.Source,
        o.VaultFolder,
        prefs,
        excludes,
        syncStatePath: statePath,
        progress: progress);
    Console.WriteLine($"uploaded={result.FilesUploaded}");
    Console.WriteLine($"skipped={result.FilesSkipped}");
    Console.WriteLine($"bytes={result.BytesUploaded}");
    return 0;
}

static async Task<int> CmdMkdirAsync(Opts o)
{
    if (o.PositionalPath is null) return Fail(2, "mkdir requires a cleartext path");
    await using var session = await OpenSessionAsync(o);
    var dirId = await session.EnsureDirectoryPathAsync(o.PositionalPath);
    Console.Error.WriteLine($"mkdir {o.PositionalPath} dirId={dirId}");
    return 0;
}

static async Task<int> CmdPutAsync(Opts o)
{
    if (o.PositionalPath is null) return Fail(2, "put requires a cleartext destination path");
    await using var session = await OpenSessionAsync(o);
    var dest = o.PositionalPath.TrimEnd('/');
    var parts = dest.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0) return Fail(2, "put destination must include a file name");
    var fileName = parts[^1];
    var parentPath = parts.Length == 1 ? "/" : "/" + string.Join('/', parts.Take(parts.Length - 1));
    var parentDirId = parentPath == "/"
        ? ""
        : await session.EnsureDirectoryPathAsync(parentPath);

    byte[] bytes;
    if (!string.IsNullOrEmpty(o.InputPath))
        bytes = await File.ReadAllBytesAsync(o.InputPath);
    else
    {
        using var ms = new MemoryStream();
        await Console.OpenStandardInput().CopyToAsync(ms);
        bytes = ms.ToArray();
    }

    var node = await session.PutFileAsync(parentDirId, fileName, bytes);
    Console.Error.WriteLine($"put {dest} ciphertext-bytes={node.Size}");
    return 0;
}

static async Task<int> CmdDeleteAsync(Opts o)
{
    if (o.PositionalPath is null) return Fail(2, "delete requires a cleartext path");
    await using var session = await OpenSessionAsync(o);
    await session.DeleteAsync(o.PositionalPath, recursive: o.Recursive);
    Console.Error.WriteLine($"deleted {o.PositionalPath}");
    return 0;
}

static async Task<int> CmdRenameAsync(Opts o)
{
    if (o.PositionalPath is null || o.RenameTo is null)
        return Fail(2, "rename requires <from> <to> cleartext paths");
    await using var session = await OpenSessionAsync(o);
    var node = await session.RenameAsync(o.PositionalPath, o.RenameTo);
    Console.Error.WriteLine($"renamed -> {o.RenameTo} ({node.Kind.ToString().ToLowerInvariant()})");
    return 0;
}

static async Task<VaultSession> OpenSessionAsync(Opts o)
{
    var secrets = CompositeSecretStore.Default;
    var profile = ResolveProfile(o);
    var password = SecretFor(secrets, o.PasswordEnv, SecretAccounts.Password, profile, "vault password");

    if (!string.IsNullOrEmpty(o.Local))
        return VaultSession.UnlockLocal(o.Local, password);

    var settings = profile is not null
        ? VaultProfilesStore.SettingsFor(profile, LegacySettingsPath())
        : LoadSettings(o);
    if (settings.IsLocal)
    {
        var path = o.Local ?? settings.LocalVaultPath;
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException("local mode requires --local DIR or localVaultPath in settings.");
        return VaultSession.UnlockLocal(path, password);
    }

    var endpoint = o.Endpoint ?? NullIfEmpty(settings.Endpoint)
        ?? throw new InvalidOperationException("missing --endpoint (or settings.json endpoint)");
    var region = o.Region ?? NullIfEmpty(settings.Region) ?? "us-east-1";
    var bucket = o.Bucket ?? NullIfEmpty(settings.Bucket)
        ?? throw new InvalidOperationException("missing --bucket (or settings.json bucket)");
    var accessKey = o.AccessKey ?? NullIfEmpty(settings.AccessKey)
        ?? throw new InvalidOperationException("missing --access-key (or settings.json accessKey)");
    var prefix = o.Prefix ?? settings.NormalizedPrefix;
    var pathStyle = o.VirtualHosted ? false : settings.PathStyle;
    var secretKey = SecretFor(secrets, o.SecretKeyEnv, SecretAccounts.SecretKey, profile, "S3 secret key");

    var prefs = LoadAppPreferences(o);
    var proxyPassword = secrets.GetSecret(SecretAccounts.ProxyPassword);
    var http = S3ObjectStore.CreateHttpClient(prefs, proxyPassword);
    var s3 = S3Settings.From(endpoint, region, bucket, accessKey, secretKey, pathStyle);
    var store = new S3ObjectStore(s3, http);
    var label = $"{bucket}/{VaultSession.NormalizePrefix(prefix)}";
    return await VaultSession.UnlockAsync(store, prefix, password, rootLabel: label);
}

static string LegacySettingsPath() =>
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako", "settings.json");

static string VaultsPath() =>
    Environment.GetEnvironmentVariable("CRYPTOMAKO_VAULTS_FILE") is { Length: > 0 } custom
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako", "vaults.json");

static VaultProfilesStore LoadVaults()
{
    var vaults = VaultProfilesStore.LoadOrMigrate(VaultsPath(), LegacySettingsPath());
    // Same migration as the app: vault #1 settings into vaults.json, secrets to per-vault accounts.
    try
    {
        if (VaultProfilesStore.AdoptLegacySettings(vaults, LegacySettingsPath()))
            vaults.Save(VaultsPath());
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultProfilesFormatException) { }
    VaultSecrets.MigrateLegacySecrets(CompositeSecretStore.Default, vaults);
    return vaults;
}

/// <summary>
/// The vault profile to use: --vault NAME, else the default vault. Explicit
/// connection flags (--local/--endpoint/--bucket/--config) bypass profiles.
/// </summary>
static VaultProfile? ResolveProfile(Opts o)
{
    var explicitConnection = !string.IsNullOrEmpty(o.Local) || !string.IsNullOrEmpty(o.Endpoint)
        || !string.IsNullOrEmpty(o.Bucket) || !string.IsNullOrEmpty(o.ConfigPath);
    if (explicitConnection && string.IsNullOrEmpty(o.Vault)) return null;
    var vaults = LoadVaults();
    if (!string.IsNullOrEmpty(o.Vault)) return vaults.Find(o.Vault);
    return vaults.Default;
}

static string SecretFor(ISecretStore store, string overrideAccount, string baseAccount, VaultProfile? profile, string label)
{
    if (overrideAccount != baseAccount || profile is null)
        return RequireSecret(store, overrideAccount, label);
    var value = VaultSecrets.Get(store, baseAccount, profile);
    if (string.IsNullOrEmpty(value))
        throw new InvalidOperationException(
            $"Set {VaultSecrets.EnvName(baseAccount, profile)} (or {baseAccount}) via env, or 'cryptomako cred set {baseAccount} --vault \"{profile.Name}\"' ({label} for vault \"{profile.Name}\"; never pass secrets on argv).");
    return value;
}

static int CmdVaults(ReadOnlySpan<string> args)
{
    if (args.Length == 0 || args[0] is "-h" or "--help")
    {
        Console.WriteLine("""
            cryptomako vaults — manage vault profiles (%APPDATA%/CryptoMako/vaults.json)

            Usage:
              cryptomako vaults list
              cryptomako vaults add [NAME] (--endpoint URL --bucket B [--prefix P] [--region R] --access-key K [--virtual-hosted] | --local DIR)
              cryptomako vaults remove NAME
              cryptomako vaults rename NAME NEW-NAME
              cryptomako vaults use NAME          # default vault to unlock / mount

            Names: 1-40 characters; letters, numbers, spaces, - _ . ( ); no leading dot;
            unique ignoring case and spaces. Default: the bucket name.
            Secrets per vault: cryptomako cred set password --vault NAME (stdin),
            or env CRYPTOMAKO_PASSWORD_<NAME> / CRYPTOMAKO_SECRET_KEY_<NAME>.
            """);
        return args.Length == 0 ? 2 : 0;
    }
    var o = ParseOpts(args[1..]);
    var vaults = LoadVaults();
    switch (args[0])
    {
        case "list":
        {
            var def = vaults.Default;
            if (vaults.Profiles.Count == 0) { Console.WriteLine("No vaults. Add one with 'cryptomako vaults add'."); return 0; }
            foreach (var p in vaults.Profiles)
            {
                var s = VaultProfilesStore.SettingsFor(p, LegacySettingsPath());
                var where = s.IsLocal ? s.LocalVaultPath : $"{s.Endpoint} {s.Bucket}/{s.NormalizedPrefix}";
                var hasPassword = !string.IsNullOrEmpty(VaultSecrets.Get(CompositeSecretStore.Default, SecretAccounts.Password, p));
                Console.WriteLine($"{(p.Id == def?.Id ? "*" : " ")} {p.Name}\t{where}\tpassword:{(hasPassword ? "set" : "missing")}\t{p.Id}");
            }
            return 0;
        }
        case "add":
        {
            var settings = !string.IsNullOrEmpty(o.Local)
                ? new VaultSettings { StorageMode = "local", LocalVaultPath = Path.GetFullPath(o.Local) }
                : new VaultSettings
                {
                    StorageMode = "s3",
                    Endpoint = o.Endpoint ?? throw new ArgumentException("vaults add requires --endpoint (or --local DIR)"),
                    Bucket = o.Bucket ?? throw new ArgumentException("vaults add requires --bucket"),
                    AccessKey = o.AccessKey ?? throw new ArgumentException("vaults add requires --access-key"),
                    Prefix = o.Prefix ?? "",
                    Region = o.Region ?? "us-east-1",
                    PathStyle = !o.VirtualHosted,
                };
            var p = vaults.Add(o.PositionalPath, settings);
            if (vaults.Profiles.Count == 1) vaults.DefaultVaultId = p.Id;
            vaults.Save(VaultsPath());
            Console.WriteLine($"added \"{p.Name}\" ({p.Id})");
            Console.Error.WriteLine($"Next: echo <password> | cryptomako cred set password --vault \"{p.Name}\"  (and secret-key for S3)");
            return 0;
        }
        case "remove":
        {
            if (o.PositionalPath is null) return Fail(2, "vaults remove requires NAME");
            var p = vaults.Remove(o.PositionalPath);
            vaults.Save(VaultsPath());
            VaultSecrets.DeleteAll(CompositeSecretStore.Default, p);
            Console.WriteLine($"removed \"{p.Name}\" (nothing on the storage was deleted)");
            return 0;
        }
        case "rename":
        {
            if (o.PositionalPath is null || o.RenameTo is null) return Fail(2, "vaults rename requires NAME NEW-NAME");
            var old = vaults.Find(o.PositionalPath).Name;
            var p = vaults.Rename(o.PositionalPath, o.RenameTo);
            vaults.Save(VaultsPath());
            Console.WriteLine($"renamed \"{old}\" -> \"{p.Name}\"");
            return 0;
        }
        case "use":
        {
            if (o.PositionalPath is null) return Fail(2, "vaults use requires NAME");
            var p = vaults.Use(o.PositionalPath);
            vaults.Save(VaultsPath());
            Console.WriteLine($"default vault: \"{p.Name}\"");
            return 0;
        }
        default:
            return Fail(2, $"unknown vaults subcommand: {args[0]}");
    }
}

static VaultSettings LoadSettings(Opts o)
{
    if (!string.IsNullOrEmpty(o.ConfigPath) && File.Exists(o.ConfigPath))
        return VaultSettings.LoadFromFile(o.ConfigPath);

    foreach (var path in new[]
             {
                 o.ConfigPath,
                 Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako", "settings.json"),
                 Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "cryptomako", "poc.json"),
             })
    {
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            return VaultSettings.LoadFromFile(path);
    }
    return new VaultSettings { StorageMode = "s3" };
}

static AppPreferences LoadAppPreferences(Opts o)
{
    var candidates = new List<string>();
    if (!string.IsNullOrEmpty(o.PreferencesPath))
        candidates.Add(o.PreferencesPath);
    candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryptoMako", "app-preferences.json"));
    foreach (var path in candidates)
    {
        if (File.Exists(path))
        {
            try { return AppPreferences.Deserialize(File.ReadAllText(path)); }
            catch { /* fall through */ }
        }
    }
    return new AppPreferences();
}


static int CmdCfApi(ReadOnlySpan<string> args)
{
    if (args.Length == 0 || args[0] is "-h" or "--help")
    {
        Console.WriteLine("""
            cryptomako cfapi status|register|unregister|connect|populate|refresh-dir|platform
              --root DIR     Sync root (default: %LOCALAPPDATA%/CryptoMako/SyncRoot)
              --account NAME Sync root account id (default: default)
              --local DIR    Vault directory for populate (CRYPTOMAKO_PASSWORD)
              --recursive    populate: seed entire tree (default: root level only; nested via FETCH_PLACEHOLDERS)
              --path PATH    refresh-dir: vault cleartext dir (default: /)
            """);
        return args.Length == 0 ? 2 : 0;
    }

    string? root = null;
    string account = "default";
    string? localVault = null;
    var recursivePopulate = false;
    string refreshPath = "/";
    var cmd = args[0];
    for (var i = 1; i < args.Length; i++)
    {
        var a = args[i];
        if (a is "--root" && i + 1 < args.Length) { root = args[++i]; continue; }
        if (a is "--account" && i + 1 < args.Length) { account = args[++i]; continue; }
        if (a is "--local" && i + 1 < args.Length) { localVault = args[++i]; continue; }
        if (a is "--path" && i + 1 < args.Length) { refreshPath = args[++i]; continue; }
        if (a is "--recursive") { recursivePopulate = true; continue; }
        return Fail(2, $"unknown cfapi flag: {a}");
    }

    root ??= Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CryptoMako", "SyncRoot");

    using var provider = new CloudFilesProvider(root);
    switch (cmd)
    {
        case "platform":
            Console.WriteLine($"supported={provider.IsWindowsCloudFilesAvailable}");
            Console.WriteLine($"info={CloudFilesProvider.TryGetPlatformInfo() ?? "n/a"}");
            return 0;
        case "status":
        {
            var st = provider.GetStatus();
            Console.WriteLine($"root={st.SyncRootPath}");
            Console.WriteLine($"platformSupported={st.PlatformSupported}");
            Console.WriteLine($"registered(in-process)={st.Registered}");
            Console.WriteLine($"connected={st.Connected}");
            Console.WriteLine($"sessionAttached={st.SessionAttached}");
            Console.WriteLine($"platformInfo={st.PlatformInfo ?? ""}");
            Console.WriteLine($"shell={st.ShellRegistration ?? ""}");
            Console.WriteLine($"shellId={st.ShellSyncRootId ?? ""}");
            Console.WriteLine($"winRt={st.WinRtShell}");
            Console.WriteLine($"policies={st.PolicySummary ?? CloudFilesProvider.SyncPolicySummary}");
            return 0;
        }
        case "register":
            provider.RegisterSyncRoot(account);
            var stReg = provider.GetStatus();
            Console.Error.WriteLine($"registered {root} account={account} shell={stReg.ShellRegistration} id={stReg.ShellSyncRootId}");
            return 0;
        case "unregister":
            provider.UnregisterSyncRoot(account);
            Console.Error.WriteLine($"unregistered {root}");
            return 0;
        case "connect":
            try { provider.RegisterSyncRoot(account); } catch { /* already registered */ }
            provider.Connect();
            // Soft parity with Desktop: bind live IExplorerViewer so Lock-shaped Disconnect works.
            var host = new MainViewModel(secrets: new EnvSecretStore());
            try
            {
                host.BindExplorerViewer(provider);
                Console.Error.WriteLine($"connected {root} explorerBound={host.IsExplorerViewerConnected} - holding 60s for Explorer callbacks");
                try { Thread.Sleep(TimeSpan.FromSeconds(60)); }
                catch (ThreadInterruptedException) { }
                host.DisconnectExplorerViewer();
            }
            finally
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            if (provider.IsConnected) provider.Disconnect();
            return 0;
        case "refresh-dir":
        {
            if (string.IsNullOrEmpty(localVault))
                return Fail(2, "refresh-dir requires --local VAULT_DIR");
            var passwordRd = Environment.GetEnvironmentVariable("CRYPTOMAKO_PASSWORD")
                ?? throw new InvalidOperationException("CRYPTOMAKO_PASSWORD required for refresh-dir");
            try { provider.RegisterSyncRoot(account); } catch { /* already */ }
            provider.Connect();
            using (var sessionRd = VaultSession.UnlockLocal(localVault, passwordRd))
            {
                provider.AttachSession(sessionRd);
                var n = provider.RefreshDirectoryAsync(refreshPath).GetAwaiter().GetResult();
                Console.Error.WriteLine($"refresh-dir {refreshPath} placeholders+={n}");
            }
            provider.Disconnect();
            return 0;
        }
        case "populate":
        {
            if (string.IsNullOrEmpty(localVault))
                return Fail(2, "populate requires --local VAULT_DIR");
            var password = Environment.GetEnvironmentVariable("CRYPTOMAKO_PASSWORD")
                ?? throw new InvalidOperationException("CRYPTOMAKO_PASSWORD required for populate");
            try { provider.RegisterSyncRoot(account); } catch { /* already */ }
            provider.Connect();
            var session = VaultSession.UnlockLocal(localVault, password);
            provider.AttachSession(session);
            var n = provider.PopulateRootPlaceholdersAsync(recursive: recursivePopulate).GetAwaiter().GetResult();
            Console.Error.WriteLine($"placeholders={n} recursive={recursivePopulate} under {root} - holding 45s; try Explorer (expand dirs -> FETCH_PLACEHOLDERS / hello.txt hydrate)");
            try { Thread.Sleep(TimeSpan.FromSeconds(45)); }
            catch (ThreadInterruptedException) { }
            provider.Disconnect();
            session.Dispose();
            return 0;
        }
        case "disconnect":
            Console.Error.WriteLine("disconnect is in-process only; exit the connect holder");
            return 0;
        default:
            return Fail(2, $"unknown cfapi command: {cmd}");
    }
}
static int CmdCred(ReadOnlySpan<string> args)
{
    if (args.Length == 0 || args[0] is "-h" or "--help")
    {
        Console.WriteLine("""
            cryptomako cred — manage secrets (env / Windows Credential Manager)

            Usage:
              cryptomako cred list
              cryptomako cred get <account> --reveal   # prints secret; refuse without --reveal
              cryptomako cred set <account>     # secret on stdin (one line); never argv
              cryptomako cred delete <account>
              (add --vault NAME to use that vault's password / secret key)

            Accounts:
              CRYPTOMAKO_PASSWORD | password
              CRYPTOMAKO_SECRET_KEY | secret-key | secret
              CRYPTOMAKO_PROXY_PASSWORD | proxy-password | proxy
            """);
        return args.Length == 0 ? 2 : 0;
    }

    var store = CompositeSecretStore.Default;
    var op = args[0];
    VaultProfile? credVault = null;
    var rest = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--vault")
        {
            if (i + 1 >= args.Length) return Fail(2, "missing value for --vault");
            credVault = LoadVaults().Find(args[++i]);
        }
        else rest.Add(args[i]);
    }
    args = rest.ToArray();
    string Scoped(string account) =>
        account is SecretAccounts.Password or SecretAccounts.SecretKey ? VaultSecrets.Account(account, credVault) : account;
    switch (op)
    {
        case "list":
            foreach (var (label, account) in KnownAccounts())
            {
                var present = !string.IsNullOrEmpty(store.GetSecret(Scoped(account)));
                var backend = WindowsCredentialStore.IsSupported ? "credman|env" : "file|env";
                Console.WriteLine($"{account}\t{(present ? "set" : "missing")}\t{backend}");
            }
            return 0;
        case "get":
        {
            if (args.Length < 2) return Fail(2, "cred get requires <account>");
            var account = Scoped(NormalizeAccount(args[1]));
            var reveal = false;
            for (var i = 2; i < args.Length; i++)
            {
                if (args[i] is "--reveal" or "-r")
                    reveal = true;
                else
                    return Fail(2, $"unknown cred get flag: {args[i]}");
            }
            if (!reveal)
                return Fail(2, "refusing to print secret; pass --reveal (avoid shells/logs that capture stdout)");
            var value = store.GetSecret(account);
            if (string.IsNullOrEmpty(value))
                return Fail(1, $"missing: {account}");
            Console.Write(value);
            if (!value.EndsWith('\n')) Console.WriteLine();
            return 0;
        }
        case "set":
        {
            if (args.Length < 2) return Fail(2, "cred set requires <account>");
            var account = Scoped(NormalizeAccount(args[1]));
            string? secret;
            if (!Console.IsInputRedirected && args.Length >= 3)
                return Fail(2, "refusing secret on argv; pipe the secret on stdin");
            using (var reader = new StreamReader(Console.OpenStandardInput()))
                secret = reader.ReadLine();
            if (string.IsNullOrEmpty(secret))
                return Fail(2, "empty secret on stdin");
            try
            {
                store.SetSecret(account, secret);
            }
            catch (PlatformNotSupportedException ex)
            {
                // On non-Windows Composite falls back to env for Set when CM unsupported.
                return Fail(1, Sanitize(ex.Message));
            }
            Console.Error.WriteLine($"set {account} ({(WindowsCredentialStore.IsSupported ? "Credential Manager" : "~/.config/cryptomako/secrets.json")})");
            return 0;
        }
        case "delete":
        {
            if (args.Length < 2) return Fail(2, "cred delete requires <account>");
            var account = Scoped(NormalizeAccount(args[1]));
            store.DeleteSecret(account);
            Console.Error.WriteLine($"deleted {account}");
            return 0;
        }
        default:
            return Fail(2, $"unknown cred subcommand: {op}");
    }
}

static IEnumerable<(string Label, string Account)> KnownAccounts() =>
[
    ("vault password", SecretAccounts.Password),
    ("S3 secret key", SecretAccounts.SecretKey),
    ("proxy password", SecretAccounts.ProxyPassword),
];

static string NormalizeAccount(string raw)
{
    var s = raw.Trim();
    return s.ToLowerInvariant() switch
    {
        "password" or "vault-password" or "pass" => SecretAccounts.Password,
        "secret-key" or "secret" or "secretkey" or "s3-secret" => SecretAccounts.SecretKey,
        "proxy-password" or "proxy" or "proxy-pass" => SecretAccounts.ProxyPassword,
        _ => s, // allow full CRYPTOMAKO_* or custom
    };
}

static Opts ParseOpts(ReadOnlySpan<string> args)
{
    string? local = null, endpoint = null, region = null, bucket = null, prefix = null, accessKey = null;
    string? configPath = null, preferencesPath = null, output = null, source = null, vaultFolder = null, syncStatePath = null;
    string passwordEnv = SecretAccounts.Password;
    string secretKeyEnv = SecretAccounts.SecretKey;
    string path = "/";
    bool recursive = false, virtualHosted = false;
    string? positional = null;
    string? renameTo = null;
    string? inputPath = null;
    string? vault = null;

    for (var i = 0; i < args.Length; i++)
    {
        var a = args[i];
        switch (a)
        {
            case "--vault": vault = NeedValue(args, ref i, a); break;
            case "--local": local = NeedValue(args, ref i, a); break;
            case "--endpoint": endpoint = NeedValue(args, ref i, a); break;
            case "--region": region = NeedValue(args, ref i, a); break;
            case "--bucket": bucket = NeedValue(args, ref i, a); break;
            case "--prefix": prefix = NeedValue(args, ref i, a); break;
            case "--access-key": accessKey = NeedValue(args, ref i, a); break;
            case "--config": configPath = NeedValue(args, ref i, a); break;
            case "--preferences": preferencesPath = NeedValue(args, ref i, a); break;
            case "--password-env": passwordEnv = NeedValue(args, ref i, a); break;
            case "--secret-key-env": secretKeyEnv = NeedValue(args, ref i, a); break;
            case "--path": path = NeedValue(args, ref i, a); break;
            case "--source": source = NeedValue(args, ref i, a); break;
            case "--vault-folder": vaultFolder = NeedValue(args, ref i, a); break;
            case "--sync-state": syncStatePath = NeedValue(args, ref i, a); break;
            case "--input":
            case "-i":
                inputPath = NeedValue(args, ref i, a); break;
            case "--output":
            case "-o":
                output = NeedValue(args, ref i, a);
                break;
            case "--virtual-hosted": virtualHosted = true; break;
            case "-R":
            case "--recursive":
                recursive = true;
                break;
            case "-h":
            case "--help":
                break;
            default:
                if (a.StartsWith('-'))
                    throw new ArgumentException($"unknown flag: {a}");
                if (positional is null) positional = a;
                else if (renameTo is null) renameTo = a;
                else throw new ArgumentException($"unexpected argument: {a}");
                break;
        }
    }

    return new Opts(local, endpoint, region, bucket, prefix, accessKey, configPath, preferencesPath,
        passwordEnv, secretKeyEnv, path, recursive, virtualHosted, positional, output,
        source, vaultFolder, syncStatePath, renameTo, inputPath, vault);
}

static string NeedValue(ReadOnlySpan<string> args, ref int i, string flag)
{
    if (i + 1 >= args.Length) throw new ArgumentException($"missing value for {flag}");
    return args[++i];
}

static string RequireSecret(ISecretStore store, string account, string label)
{
    var value = store.GetSecret(account);
    if (string.IsNullOrEmpty(value))
        throw new InvalidOperationException(
            $"Set {account} via env or Credential Manager ({label}; never pass secrets on argv).");
    return value;
}

static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

static string Sanitize(string message) => message.Replace('\n', ' ').Replace('\r', ' ');

static int Fail(int code, string message)
{
    Console.Error.WriteLine($"error: {message}");
    return code;
}

static void PrintHelp()
{
    Console.WriteLine("""
        cryptomako — CryptoMako Windows CLI (Cryptomator format 8)

        Usage:
          cryptomako unlock (--local DIR | S3 flags)
          cryptomako ls     (...) [--path /] [-R]
          cryptomako cat    (...) <cleartext-path>
          cryptomako get    (...) <cleartext-path> --output FILE
          cryptomako stat   (...) <cleartext-path>
          cryptomako sync   (...) --source DIR --vault-folder NAME
          cryptomako delete (...) <cleartext-path> [-R]
          cryptomako rename (...) <from> <to>
          cryptomako mkdir  (...) <cleartext-path>
          cryptomako put    (...) <cleartext-path> [--input FILE | stdin]
          cryptomako cfapi  status|register|unregister|connect|platform
          cryptomako cred   list|get|set|delete <account> [--vault NAME]
          cryptomako vaults list|add|remove|rename|use

        Connection:
          --vault NAME             Use this vault profile (default: 'vaults use' choice, else the first)
          --local DIR              Unlock a vault directory on disk
          --endpoint URL           S3 API URL (https only)
          --region NAME            AWS region (default us-east-1)
          --bucket NAME            Bucket name
          --prefix PATH            Vault folder prefix (trailing / added)
          --access-key KEY         Access key id
          --virtual-hosted         Virtual-hosted-style URLs (default: path-style)
          --config FILE            Non-secret settings.json
          --preferences FILE       Non-secret app-preferences.json (proxy / sync workers)

        Secrets (env or Windows Credential Manager; never argv / JSON):
          CRYPTOMAKO_PASSWORD
          CRYPTOMAKO_SECRET_KEY
          CRYPTOMAKO_PROXY_PASSWORD

        Sync workers (app-preferences.json): syncSmallPutConcurrency (1â€“256, default 96),
          syncMediumPutConcurrency (1â€“128, default 32), syncLargePutConcurrency (1â€“16, default 4),
          limitSyncUploadBandwidth + syncUploadCapMbps (min 1).

        Credentials:
          cryptomako cred list|get|set|delete <account>
          get requires --reveal (prints secret to stdout)
          set reads secret from stdin (never argv)
        """);
}

sealed record Opts(
    string? Local,
    string? Endpoint,
    string? Region,
    string? Bucket,
    string? Prefix,
    string? AccessKey,
    string? ConfigPath,
    string? PreferencesPath,
    string PasswordEnv,
    string SecretKeyEnv,
    string Path,
    bool Recursive,
    bool VirtualHosted,
    string? PositionalPath,
    string? Output,
    string? Source,
    string? VaultFolder,
    string? SyncStatePath,
    string? RenameTo,
    string? InputPath,
    string? Vault);







