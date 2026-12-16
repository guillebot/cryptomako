#pragma warning disable CA1416 // Windows-only; every test returns early on other OSes.
using System.Diagnostics;
using System.Text;
using CryptoMako.CfApi;
using Xunit;
using Xunit.Abstractions;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// Create / modify / rename / move / delete through the real filesystem from another process
/// (CfAPI only notifies for other processes, like Explorer), including the
/// "already exists in the vault → link, don't fail" cases. Throwaway roots on a temp vault copy.
/// </summary>
public sealed class CfApiMutationCallbackTests
{
    private readonly ITestOutputHelper _out;
    public CfApiMutationCallbackTests(ITestOutputHelper output) => _out = output;

    private static string Q(string s) => TestSyncRoot.Q(s);

    private async Task<HashSet<string>> VaultTree(TestSyncRoot t)
    {
        await using var r = t.OpenRemote();
        return (await r.ListAsync("/", recursive: true)).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<string> VaultText(TestSyncRoot t, string path)
    {
        await using var r = t.OpenRemote();
        return Encoding.UTF8.GetString(await r.CatAsync(path));
    }

    private static Task<bool> Settled(TestSyncRoot t, int timeoutMs = 20000) =>
        TestSyncRoot.WaitUntilAsync(() => Task.FromResult(t.Provider.PendingUploads == 0 && t.Provider.PendingLocalItems.Count == 0), timeoutMs);

    private Task<bool> InVault(TestSyncRoot t, string path, int timeoutMs = 20000) =>
        TestSyncRoot.WaitUntilAsync(async () => (await VaultTree(t)).Contains(path), timeoutMs);

    private void Ps(string script)
    {
        var o = TestSyncRoot.Ps(script);
        if (o.Length > 0) _out.WriteLine("ps: " + o);
        Assert.DoesNotContain("PSERR", o);
    }

    private static void AssertNoConflictCopies(IEnumerable<string> tree) =>
        Assert.DoesNotContain(tree, p => VaultSession.IsConflictCopyName(p.TrimEnd('/').Split('/')[^1]));

    [Fact]
    public async Task New_file_uploads_and_becomes_in_sync_placeholder()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        Ps($"Set-Content -LiteralPath {Q(t.Fs("new file.txt"))} -Value 'brand new' -NoNewline");
        Assert.True(await InVault(t, "/new file.txt"), "new local file never reached the vault");
        Assert.True(await Settled(t));
        Assert.Equal("brand new", await VaultText(t, "/new file.txt"));
        Assert.Equal(true, CloudFilesProvider.IsPlaceholder(t.Fs("new file.txt")));
        Assert.Empty(t.Provider.DirtyFiles);
    }

    [Fact]
    public async Task New_folder_tree_and_empty_folder_upload()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        Ps($"New-Item -ItemType Directory -Force {Q(t.Fs("proj", "src", "ünï"))} | Out-Null; " +
           $"Set-Content -LiteralPath {Q(t.Fs("proj", "readme.md"))} -Value 'readme' -NoNewline; " +
           $"Set-Content -LiteralPath {Q(t.Fs("proj", "src", "ünï", "main.c"))} -Value 'int main(){{}}' -NoNewline; " +
           $"New-Item -ItemType Directory {Q(t.Fs("empty folder"))} | Out-Null");
        Assert.True(await InVault(t, "/proj/src/ünï/main.c"), "nested new file never reached the vault");
        Assert.True(await InVault(t, "/empty folder/"), "empty new folder never reached the vault");
        Assert.True(await Settled(t));
        var tree = await VaultTree(t);
        Assert.Contains("/proj/readme.md", tree);
        Assert.Equal("int main(){}", await VaultText(t, "/proj/src/ünï/main.c"));
        foreach (var p in new[] { t.Fs("proj"), t.Fs("proj", "src"), t.Fs("proj", "src", "ünï"), t.Fs("empty folder") })
            Assert.Equal(true, CloudFilesProvider.IsPlaceholder(p));
        Assert.Contains("main.c", TestSyncRoot.CrossProcessList(t.Fs("proj", "src", "ünï")));
    }

    [Fact]
    public async Task Editing_a_placeholder_writes_back_once_without_spurious_conflict_copy()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        // Dehydrated edit (open + truncate) and a hydrated edit (read, then write).
        Ps($"Set-Content -LiteralPath {Q(t.Fs("hello.txt"))} -Value 'edited once' -NoNewline");
        Assert.True(await TestSyncRoot.WaitUntilAsync(async () => await VaultText(t, "/hello.txt") == "edited once"));
        Ps($"$null = Get-Content -LiteralPath {Q(t.Fs("notes", "todo.md"))}; Add-Content -LiteralPath {Q(t.Fs("notes", "todo.md"))} -Value 'more'");
        Assert.True(await TestSyncRoot.WaitUntilAsync(async () => (await VaultText(t, "/notes/todo.md")).Contains("more")));
        Assert.True(await Settled(t));
        await Task.Delay(1500);
        AssertNoConflictCopies(await VaultTree(t));
        Assert.Empty(t.Provider.DirtyFiles);
    }

    [Fact]
    public async Task Rename_and_move_finish_quickly_and_renamed_items_still_hydrate()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        var sw = Stopwatch.StartNew();
        // Unicode file, dehydrated: rename then read (its FileIdentity still says the old path).
        Ps($"Rename-Item -LiteralPath {Q(t.Fs("café résumé.txt"))} -NewName 'résumé final.txt'");
        Ps($"Move-Item -LiteralPath {Q(t.Fs("hello.txt"))} -Destination {Q(t.Fs("notes", "hello moved.txt"))}");
        // Folder rename: children keep their old FileIdentity ("/notes/todo.md").
        Ps($"Rename-Item -LiteralPath {Q(t.Fs("notes"))} -NewName 'notes renamed'");
        sw.Stop();
        _out.WriteLine("renames took " + sw.ElapsedMilliseconds + " ms");
        Assert.True(sw.ElapsedMilliseconds < 30000, "rename blocked (CfAPI timeout is 60 s)");

        var tree = await VaultTree(t);
        Assert.Contains("/résumé final.txt", tree);
        Assert.DoesNotContain("/café résumé.txt", tree);
        Assert.Contains("/notes renamed/hello moved.txt", tree);
        Assert.Contains("/notes renamed/todo.md", tree);
        Assert.DoesNotContain("/notes/", tree);
        Assert.DoesNotContain("/hello.txt", tree);

        Assert.StartsWith("READ OK", TestSyncRoot.CrossProcessRead(t.Fs("résumé final.txt")));
        var todo = TestSyncRoot.CrossProcessRead(t.Fs("notes renamed", "todo.md"));
        _out.WriteLine(todo);
        Assert.StartsWith("READ OK", todo);
        Assert.Equal((await VaultText(t, "/notes renamed/todo.md")).Trim(), File.ReadAllText(t.Fs("notes renamed", "todo.md")).Trim());
        Assert.True(await Settled(t));
        AssertNoConflictCopies(await VaultTree(t));
    }

    [Fact]
    public async Task Deleting_files_and_folders_removes_them_from_the_vault()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        Ps($"Remove-Item -LiteralPath {Q(t.Fs("hello.txt"))} -Force; Remove-Item -LiteralPath {Q(t.Fs("bin"))} -Recurse -Force");
        var tree = await VaultTree(t);
        Assert.DoesNotContain("/hello.txt", tree);
        Assert.DoesNotContain("/bin/", tree);
        Assert.DoesNotContain("/bin/tiny.png", tree);
        Assert.Contains("/notes/todo.md", tree);
    }

    [Fact]
    public async Task Moving_out_of_the_sync_root_is_refused_and_the_vault_keeps_the_file()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        var outside = Path.Combine(t.BaseDir, "outside-recycle");
        Directory.CreateDirectory(outside);
        // Like "Move to Recycle Bin": a rename whose target is outside the root → fail closed.
        var o = TestSyncRoot.Ps($"Move-Item -LiteralPath {Q(t.Fs("hello.txt"))} -Destination {Q(Path.Combine(outside, "hello.txt"))}");
        _out.WriteLine(o);
        Assert.Contains("PSERR", o);
        Assert.Contains("/hello.txt", await VaultTree(t));
        Assert.True(File.Exists(t.Fs("hello.txt")), "refused move must leave the placeholder in place");
        Assert.False(File.Exists(Path.Combine(outside, "hello.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Folder_that_already_exists_in_the_vault_is_linked_not_duplicated(bool createdWhileLocked)
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        if (createdWhileLocked)
        {
            // Created on this PC while the vault was locked, and on another device meanwhile:
            // unlock must link the local folder to the vault's (the macOS "stuck pending" case).
            TestSyncRoot.CrossProcessList(t.Root); // Explorer opened the folder (fully populated)
            t.Lock();
            Directory.CreateDirectory(t.Fs("shared"));
            File.WriteAllText(t.Fs("shared", "local.txt"), "from pc");
            await using (var remote = t.OpenRemote())
                await remote.PutAtCleartextPathAsync("/shared/server.txt", Encoding.UTF8.GetBytes("from server"));
            t.Unlock();
        }
        else
        {
            // Online: another device created /shared after this PC listed the root. A name lookup
            // surfaces the vault's folder, so creating it merges into it.
            await using (var remote = t.OpenRemote())
                await remote.PutAtCleartextPathAsync("/shared/server.txt", Encoding.UTF8.GetBytes("from server"));
            Ps($"New-Item -ItemType Directory -Force {Q(t.Fs("shared"))} | Out-Null; Set-Content -LiteralPath {Q(t.Fs("shared", "local.txt"))} -Value 'from pc' -NoNewline");
        }
        Assert.True(await InVault(t, "/shared/local.txt"), "local file in the linked folder never reached the vault");
        Assert.True(await Settled(t));

        await using (var check = t.OpenRemote())
        {
            var root = await check.ListNodesAsync("/");
            Assert.Single(root, n => n.CleartextName == "shared");
            Assert.Equal(NodeKind.Directory, root.Single(n => n.CleartextName == "shared").Kind);
            var kids = (await check.ListAsync("/shared", recursive: false)).ToHashSet();
            Assert.Equal(new HashSet<string> { "server.txt", "local.txt" }, kids);
        }
        AssertNoConflictCopies(await VaultTree(t));
        Assert.Equal(true, CloudFilesProvider.IsPlaceholder(t.Fs("shared")));
        var list = TestSyncRoot.CrossProcessList(t.Fs("shared"));
        _out.WriteLine(list);
        Assert.Contains("server.txt", list);
        Assert.Contains("local.txt", list);
        Assert.EndsWith("from server", TestSyncRoot.CrossProcessRead(t.Fs("shared", "server.txt")));
        Assert.Empty(t.Provider.DirtyFiles);
    }

    [Fact]
    public async Task File_that_already_exists_in_the_vault_with_same_content_is_linked()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        TestSyncRoot.CrossProcessList(t.Root); // Explorer opened the folder (fully populated)
        t.Lock();
        File.WriteAllText(t.Fs("same.txt"), "identical");
        await using (var remote = t.OpenRemote())
            await remote.PutAtCleartextPathAsync("/same.txt", Encoding.UTF8.GetBytes("identical"));
        t.Unlock();
        Assert.True(await TestSyncRoot.WaitUntilAsync(() => Task.FromResult(CloudFilesProvider.IsPlaceholder(t.Fs("same.txt")) == true)));
        Assert.True(await Settled(t));
        var tree = await VaultTree(t);
        AssertNoConflictCopies(tree);
        Assert.Equal("identical", await VaultText(t, "/same.txt"));
    }

    [Fact]
    public async Task File_that_already_exists_in_the_vault_with_other_content_keeps_server_copy_and_saves_ours_as_conflict()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        // Written on this PC while locked; another device wrote the same name meanwhile.
        TestSyncRoot.CrossProcessList(t.Root); // Explorer opened the folder (fully populated)
        t.Lock();
        File.WriteAllText(t.Fs("report.txt"), "pc version");
        await using (var remote = t.OpenRemote())
            await remote.PutAtCleartextPathAsync("/report.txt", Encoding.UTF8.GetBytes("server version"));
        t.Unlock();
        t.Session.ConflictDeviceName = "TESTPC";
        Assert.True(await TestSyncRoot.WaitUntilAsync(async () => (await VaultTree(t)).Any(p => p.StartsWith("/report (Conflict from TESTPC ", StringComparison.Ordinal))));
        Assert.True(await Settled(t));
        Assert.Equal("server version", await VaultText(t, "/report.txt"));
        var copy = (await VaultTree(t)).Single(p => p.StartsWith("/report (Conflict from TESTPC ", StringComparison.Ordinal));
        Assert.True(VaultSession.IsConflictCopyName(copy.TrimStart('/')));
        Assert.EndsWith(".txt", copy);
        Assert.Equal("pc version", await VaultText(t, copy));
        // Local tree matches the vault: our copy under the conflict name, the server's under the original.
        Assert.Equal("pc version", File.ReadAllText(t.Fs(copy.TrimStart('/'))));
        Assert.EndsWith("server version", TestSyncRoot.CrossProcessRead(t.Fs("report.txt")));
    }

    [Fact]
    public async Task Pending_new_items_are_counted_and_listed_for_preservation_until_uploaded()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        t.Provider.LocalChangeQuietPeriod = TimeSpan.FromHours(1); // hold uploads
        Ps($"New-Item -ItemType Directory {Q(t.Fs("held"))} | Out-Null; Set-Content -LiteralPath {Q(t.Fs("held", "a.txt"))} -Value 'a' -NoNewline");
        Assert.True(await TestSyncRoot.WaitUntilAsync(() => Task.FromResult(t.Provider.DirtyFiles.Any(f => f.EndsWith("a.txt")))));
        Assert.True(t.Provider.PendingUploads > 0);
        Assert.DoesNotContain("/held/a.txt", await VaultTree(t));

        Assert.Equal(0, await t.Provider.FlushLocalChangesAsync());
        Assert.Contains("/held/a.txt", await VaultTree(t));
        Assert.Equal(0, t.Provider.PendingUploads);
        Assert.Empty(t.Provider.DirtyFiles);
    }

    [Fact]
    public async Task Lock_and_unlock_leave_no_stuck_items()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        Ps($"Set-Content -LiteralPath {Q(t.Fs("before-lock.txt"))} -Value 'one' -NoNewline");
        Assert.True(await InVault(t, "/before-lock.txt"));
        Assert.True(await Settled(t));

        t.Lock();
        Assert.False(t.Provider.IsConnected);
        // Created while locked (provider disconnected): picked up on unlock.
        File.WriteAllText(t.Fs("while-locked.txt"), "two");
        t.Unlock();
        Assert.True(t.Provider.IsConnected);
        Assert.True(await InVault(t, "/while-locked.txt"), "item created while locked never uploaded");
        Assert.True(await Settled(t));
        Assert.Equal(0, t.Provider.PendingUploads);
        Assert.Empty(t.Provider.DirtyFiles);
        Assert.Equal(true, CloudFilesProvider.IsPlaceholder(t.Fs("while-locked.txt")));
        var list = TestSyncRoot.CrossProcessList(t.Root);
        Assert.Contains("before-lock.txt", list);
        Assert.Contains("while-locked.txt", list);
        Assert.EndsWith("one", TestSyncRoot.CrossProcessRead(t.Fs("before-lock.txt")));
    }

    [Fact]
    public async Task Office_lock_and_temp_files_are_never_uploaded()
    {
        if (!TestSyncRoot.Supported) return;
        await using var t = await TestSyncRoot.StartAsync();
        Ps($"Set-Content -LiteralPath {Q(t.Fs("~$report.docx"))} -Value 'lock'; Set-Content -LiteralPath {Q(t.Fs("save.tmp"))} -Value 'tmp'; Set-Content -LiteralPath {Q(t.Fs("real.docx"))} -Value 'doc'");
        Assert.True(await InVault(t, "/real.docx"));
        await Task.Delay(1500);
        var tree = await VaultTree(t);
        Assert.DoesNotContain("/~$report.docx", tree);
        Assert.DoesNotContain("/save.tmp", tree);
    }
}
