using System.Runtime.InteropServices;
using System.Text;
using CryptoMako.Vault;
using CryptoMako.WinFsp;
using Fsp;
using Xunit;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace CryptoMako.Vault.Tests;

public class WinFspRuntimeTests
{
    [Fact]
    public void Installed_when_registry_points_at_dir_with_x64_dll()
    {
        var rt = new WinFspRuntime(
            key => key == WinFspRuntime.RegistryPathWow64 ? @"C:\Program Files (x86)\WinFsp" : null,
            path => path == @"C:\Program Files (x86)\WinFsp\bin\winfsp-x64.dll");
        Assert.True(rt.IsInstalled);
        Assert.Equal(@"C:\Program Files (x86)\WinFsp\bin\winfsp-x64.dll", rt.NativeDllPath);
    }

    [Fact]
    public void Falls_back_to_native_registry_view()
    {
        var rt = new WinFspRuntime(
            key => key == WinFspRuntime.RegistryPathNative ? @"D:\WinFsp" : null,
            path => path == @"D:\WinFsp\bin\winfsp-x64.dll");
        Assert.True(rt.IsInstalled);
    }

    [Fact]
    public void Missing_when_registry_absent()
    {
        var rt = new WinFspRuntime(_ => null, _ => true);
        Assert.False(rt.IsInstalled);
        Assert.Null(rt.InstallDir);
    }

    [Fact]
    public void Missing_when_dll_absent()
    {
        var rt = new WinFspRuntime(_ => @"C:\WinFsp", _ => false);
        Assert.False(rt.IsInstalled);
    }

    [Fact]
    public void Registry_errors_are_treated_as_missing()
    {
        var rt = new WinFspRuntime(_ => throw new System.Security.SecurityException("denied"), _ => true);
        Assert.False(rt.IsInstalled);
    }

    [Fact]
    public void Real_probe_does_not_throw()
    {
        var rt = new WinFspRuntime();
        _ = rt.IsInstalled; // monster has WinFsp; other machines may not. Only require no exception.
    }
}

public class DriveLetterAllocatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cryptomako-mounts-" + Guid.NewGuid().ToString("N"));
    private string MountsPath => Path.Combine(_dir, "CryptoMako", "mounts.json");

    public DriveLetterAllocatorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static HashSet<char> Used(string letters) => letters.ToCharArray().ToHashSet();

    [Fact]
    public void Picks_Z_first_then_downwards_skipping_used_letters()
    {
        var used = Used("C");
        var a = new DriveLetterAllocator(MountsPath, () => used);
        Assert.Equal("Z:", a.Allocate("v1"));
        used.Add('Z');
        Assert.Equal("Y:", a.Allocate("v2"));
        used.Add('Y');
        used.Add('X');
        Assert.Equal("W:", a.Allocate("v3"));
    }

    [Fact]
    public void Honors_remembered_letter_when_free_and_falls_back_when_taken()
    {
        var used = Used("C");
        var a = new DriveLetterAllocator(MountsPath, () => used);
        Assert.Equal("Z:", a.Allocate("v1"));
        used.Add('Z');
        Assert.Equal("Y:", a.Allocate("v2")); // remembered Z, but Z is in use now
        used.Remove('Z');
        var reloaded = new DriveLetterAllocator(MountsPath, () => used);
        Assert.Equal("Y:", reloaded.RememberedLetter("v2"));
        Assert.Equal("Y:", reloaded.Allocate("v2"));
        Assert.Equal("Z:", reloaded.Allocate("v1"));
    }

    [Fact]
    public void Reserved_letters_of_other_mounted_vaults_are_skipped()
    {
        var a = new DriveLetterAllocator(MountsPath, () => Used("C"));
        Assert.Equal("Y:", a.Allocate("v1", reserved: new[] { "Z:" }));
    }

    [Fact]
    public void Never_goes_below_D()
    {
        var all = new HashSet<char>("DEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray());
        var a = new DriveLetterAllocator(MountsPath, () => all);
        Assert.Throws<IOException>(() => a.Allocate("v1"));
        all.Remove('D');
        Assert.Equal("D:", a.Allocate("v1"));
    }

    [Fact]
    public void Persists_and_reloads_mounts_json()
    {
        var a = new DriveLetterAllocator(MountsPath, () => Used("CX"));
        var l1 = a.Allocate("vault-a");
        var l2 = a.Allocate("vault-b");
        Assert.True(File.Exists(MountsPath));
        var json = File.ReadAllText(MountsPath);
        Assert.Contains("vault-a", json);
        Assert.DoesNotContain("vaults.json", MountsPath);

        var b = new DriveLetterAllocator(MountsPath, () => Used("CX"));
        Assert.Equal(l1, b.RememberedLetter("vault-a"));
        Assert.Equal(l2, b.RememberedLetter("VAULT-B"));
        Assert.Null(b.RememberedLetter("nope"));
        b.Forget("vault-a");
        Assert.Null(new DriveLetterAllocator(MountsPath, () => Used("C")).RememberedLetter("vault-a"));
    }

    [Fact]
    public void Corrupt_mounts_json_is_ignored()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MountsPath)!);
        File.WriteAllText(MountsPath, "{ not json");
        var a = new DriveLetterAllocator(MountsPath, () => Used("C"));
        Assert.Equal("Z:", a.Allocate("v1"));
    }

    [Fact]
    public void Default_path_is_under_isolated_local_appdata_in_tests()
    {
        var p = DriveLetterAllocator.DefaultMountsPath();
        var iso = Environment.GetEnvironmentVariable("CRYPTOMAKO_LOCALAPPDATA_DIR");
        Assert.False(string.IsNullOrEmpty(iso), "test isolation must set CRYPTOMAKO_LOCALAPPDATA_DIR");
        Assert.StartsWith(Path.GetFullPath(iso!).TrimEnd('\\'), Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("mounts.json", p);
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako");
        if (!Path.GetFullPath(iso!).StartsWith(real, StringComparison.OrdinalIgnoreCase))
            Assert.False(Path.GetFullPath(p).StartsWith(real + "\\", StringComparison.OrdinalIgnoreCase) && !Path.GetFullPath(iso!).StartsWith(real, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Counts object-store calls so tests can prove noise paths never hit the store.</summary>
internal sealed class CountingReadStore : IObjectStore
{
    private readonly IObjectStore _inner;
    public int Calls;
    public CountingReadStore(IObjectStore inner) => _inner = inner;
    public Task<byte[]> GetObjectAsync(string key, CancellationToken ct = default) { Calls++; return _inner.GetObjectAsync(key, ct); }
    public Task GetObjectAsync(string key, string destinationPath, CancellationToken ct = default) { Calls++; return _inner.GetObjectAsync(key, destinationPath, ct); }
    public Task<ObjectRangeResult> GetObjectRangeAsync(string key, long offset, long length, CancellationToken ct = default) { Calls++; return _inner.GetObjectRangeAsync(key, offset, length, ct); }
    public Task<ListedObject> HeadObjectAsync(string key, CancellationToken ct = default) { Calls++; return _inner.HeadObjectAsync(key, ct); }
    public Task<PrefixListing> ListImmediateAsync(string prefix, CancellationToken ct = default) { Calls++; return _inner.ListImmediateAsync(prefix, ct); }
    public Task PutObjectAsync(string key, byte[] data, CancellationToken ct = default) => _inner.PutObjectAsync(key, data, ct);
    public Task PutObjectAsync(string key, string sourceFilePath, CancellationToken ct = default) => _inner.PutObjectAsync(key, sourceFilePath, ct);
    public Task DeleteObjectAsync(string key, CancellationToken ct = default) => _inner.DeleteObjectAsync(key, ct);
}

public class VaultWinFspFileSystemTests : IDisposable
{
    private const string Password = "phase2-test-password";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cryptomako-winfsp-" + Guid.NewGuid().ToString("N"));
    private readonly VaultSession _session;
    private readonly CountingReadStore _store;
    private readonly VaultWinFspFileSystem _fs;
    private readonly byte[] _big;

    public VaultWinFspFileSystemTests()
    {
        Directory.CreateDirectory(_dir);
        VaultCreator.CreateAsync(new DirectoryObjectStore(_dir), "", Password, scryptCostParam: 2).GetAwaiter().GetResult().Dispose();
        _store = new CountingReadStore(new DirectoryObjectStore(_dir));
        _session = VaultSession.UnlockAsync(_store, "", Password).GetAwaiter().GetResult();
        _session.PutAtCleartextPathAsync("/hello.txt", Encoding.UTF8.GetBytes("hello cryptomako\n")).GetAwaiter().GetResult();
        _big = new byte[200_000];
        new Random(7).NextBytes(_big);
        _session.PutAtCleartextPathAsync("/docs/big.bin", _big).GetAwaiter().GetResult();
        _session.PutAtCleartextPathAsync("/docs/sub/n.txt", Encoding.UTF8.GetBytes("nested")).GetAwaiter().GetResult();
        _session.PutAtCleartextPathAsync("/empty.bin", Array.Empty<byte>()).GetAwaiter().GetResult();
        _fs = new VaultWinFspFileSystem(_session, "CryptoMako - test");
    }

    public void Dispose()
    {
        _session.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void Put(string path, string text) => _session.PutAtCleartextPathAsync(path, Encoding.UTF8.GetBytes(text)).GetAwaiter().GetResult();

    private (int Status, object? Node, object? Desc, FileInfo Info, string? Name) Open(string path)
    {
        var s = _fs.Open(path, 0, 0, out var node, out var desc, out var info, out var name);
        return (s, node, desc, info, name);
    }

    private byte[] ReadAll(object node, object desc, long offset, int length, out int status)
    {
        var ptr = Marshal.AllocHGlobal(Math.Max(1, length));
        try
        {
            status = _fs.Read(node, desc, ptr, (ulong)offset, (uint)length, out var got);
            var buf = new byte[got];
            Marshal.Copy(ptr, buf, 0, (int)got);
            return buf;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private List<string> ListDir(string path)
    {
        var o = Open(path);
        Assert.Equal(NtStatus.Success, o.Status);
        var names = new List<string>();
        object ctx = null!;
        while (_fs.ReadDirectoryEntry(o.Node!, o.Desc!, null!, null!, ref ctx, out var name, out _))
            names.Add(name);
        _fs.Close(o.Node!, o.Desc!);
        return names;
    }

    [Fact]
    public void Path_normalization_between_windows_and_vault_paths()
    {
        Assert.Equal("/", VaultWinFspFileSystem.ToVaultPath("\\"));
        Assert.Equal("/", VaultWinFspFileSystem.ToVaultPath(""));
        Assert.Equal("/a/b", VaultWinFspFileSystem.ToVaultPath("\\a\\b"));
        Assert.Equal("/a/b", VaultWinFspFileSystem.ToVaultPath("\\a\\b\\"));
        Assert.Equal("/a/b", VaultWinFspFileSystem.ToVaultPath("/a//b"));
        Assert.Equal("\\a\\b", VaultWinFspFileSystem.ToWindowsPath("/a/b"));
    }

    [Fact]
    public void GetVolumeInfo_reports_label_and_no_free_space()
    {
        Assert.Equal(NtStatus.Success, _fs.GetVolumeInfo(out VolumeInfo vi));
        Assert.True(vi.TotalSize > 0);
        Assert.Equal(0UL, vi.FreeSize);
    }

    [Fact]
    public void GetSecurityByName_distinguishes_files_dirs_and_missing()
    {
        byte[] sd = null!;
        Assert.Equal(NtStatus.Success, _fs.GetSecurityByName("\\hello.txt", out var fa, ref sd));
        Assert.Equal(0u, fa & (uint)FileAttributes.Directory);
        Assert.NotEqual(0u, fa & (uint)FileAttributes.ReadOnly);

        Assert.Equal(NtStatus.Success, _fs.GetSecurityByName("\\docs", out var da, ref sd));
        Assert.NotEqual(0u, da & (uint)FileAttributes.Directory);

        Assert.Equal(NtStatus.Success, _fs.GetSecurityByName("\\", out _, ref sd));
        Assert.Equal(NtStatus.Success, _fs.GetSecurityByName("\\HELLO.TXT", out _, ref sd)); // case-insensitive

        Assert.Equal(NtStatus.ObjectNameNotFound, _fs.GetSecurityByName("\\missing.txt", out _, ref sd));
        Assert.Equal(NtStatus.ObjectPathNotFound, _fs.GetSecurityByName("\\nodir\\x.txt", out _, ref sd));
        Assert.Equal(NtStatus.ObjectPathNotFound, _fs.GetSecurityByName("\\hello.txt\\x.txt", out _, ref sd));
    }

    [Fact]
    public void Open_reports_size_and_normalized_name_and_close_releases_reader()
    {
        var o = Open("\\HELLO.txt");
        Assert.Equal(NtStatus.Success, o.Status);
        Assert.Equal((ulong)"hello cryptomako\n".Length, o.Info.FileSize);
        Assert.Equal("\\hello.txt", o.Name);
        var h = Assert.IsType<VaultFileHandle>(o.Desc!);
        Assert.False(h.ReaderOpened);
        ReadAll(o.Node!, o.Desc!, 0, 5, out _);
        Assert.True(h.ReaderOpened);
        _fs.Close(o.Node!, o.Desc!);
        Assert.False(h.ReaderOpened);

        Assert.Equal(NtStatus.ObjectNameNotFound, Open("\\nope.txt").Status);
        Assert.Equal(NtStatus.FileIsADirectory, _fs.Open("\\docs", 0x40 /*FILE_NON_DIRECTORY_FILE*/, 0, out _, out _, out _, out _));
        Assert.Equal(NtStatus.NotADirectory, _fs.Open("\\hello.txt", 0x1 /*FILE_DIRECTORY_FILE*/, 0, out _, out _, out _, out _));
    }

    [Fact]
    public void Read_offset_zero_unaligned_multichunk_and_eof()
    {
        var o = Open("\\docs\\big.bin");
        Assert.Equal(NtStatus.Success, o.Status);
        Assert.Equal((ulong)_big.Length, o.Info.FileSize);

        Assert.Equal(_big[..100], ReadAll(o.Node!, o.Desc!, 0, 100, out var s0));
        Assert.Equal(NtStatus.Success, s0);

        Assert.Equal(_big[12345..(12345 + 77777)], ReadAll(o.Node!, o.Desc!, 12345, 77777, out var s1));
        Assert.Equal(NtStatus.Success, s1);

        Assert.Equal(_big, ReadAll(o.Node!, o.Desc!, 0, _big.Length + 500, out var s2)); // clamped at EOF
        Assert.Equal(NtStatus.Success, s2);

        Assert.Empty(ReadAll(o.Node!, o.Desc!, _big.Length, 10, out var s3));
        Assert.Equal(NtStatus.EndOfFile, s3);
        Assert.Equal(NtStatus.EndOfFile, ReadAll(o.Node!, o.Desc!, _big.Length + 9999, 10, out var s4) is var _ ? s4 : s4);

        var all = new MemoryStream();
        for (long off = 0; off < _big.Length;)
        {
            var chunk = ReadAll(o.Node!, o.Desc!, off, 30000, out _);
            all.Write(chunk);
            off += chunk.Length;
        }
        Assert.Equal(_big, all.ToArray());
        _fs.Close(o.Node!, o.Desc!);

        var e = Open("\\empty.bin");
        Assert.Equal(0UL, e.Info.FileSize);
        Assert.Equal(NtStatus.EndOfFile, ReadAll(e.Node!, e.Desc!, 0, 10, out var se) is var _2 ? se : se);

        var d = Open("\\docs");
        Assert.Equal(NtStatus.FileIsADirectory, ReadAll(d.Node!, d.Desc!, 0, 10, out var sd) is var _3 ? sd : sd);
    }

    [Fact]
    public void ReadDirectory_lists_root_and_subdirectory_with_dot_entries()
    {
        var root = ListDir("\\");
        Assert.Equal(".", root[0]);
        Assert.Equal("..", root[1]);
        Assert.Contains("hello.txt", root);
        Assert.Contains("docs", root);
        Assert.Contains("empty.bin", root);

        var docs = ListDir("\\docs");
        Assert.Equal(new[] { ".", ".." }, docs.Take(2));
        Assert.Contains("big.bin", docs);
        Assert.Contains("sub", docs);

        // Marker resumes after the named entry.
        var o = Open("\\");
        object ctx = null!;
        var after = new List<string>();
        while (_fs.ReadDirectoryEntry(o.Node!, o.Desc!, null!, ".", ref ctx, out var name, out _))
            after.Add(name);
        Assert.Equal("..", after[0]);
    }

    [Fact]
    public void GetFileInfo_and_GetDirInfoByName()
    {
        var o = Open("\\docs\\big.bin");
        Assert.Equal(NtStatus.Success, _fs.GetFileInfo(o.Node!, o.Desc!, out var fi));
        Assert.Equal((ulong)_big.Length, fi.FileSize);

        var d = Open("\\docs");
        Assert.Equal(NtStatus.Success, _fs.GetDirInfoByName(d.Node!, d.Desc!, "BIG.bin", out var norm, out var di));
        Assert.Equal("big.bin", norm);
        Assert.Equal((ulong)_big.Length, di.FileSize);
        Assert.Equal(NtStatus.Success, _fs.GetDirInfoByName(d.Node!, d.Desc!, "sub", out _, out var si));
        Assert.NotEqual(0u, si.FileAttributes & (uint)FileAttributes.Directory);
        Assert.Equal(NtStatus.ObjectNameNotFound, _fs.GetDirInfoByName(d.Node!, d.Desc!, "missing", out _, out _));
        Assert.Equal(NtStatus.Success, _fs.GetDirInfoByName(d.Node!, d.Desc!, "..", out _, out _));
        Assert.Equal(NtStatus.NotADirectory, _fs.GetDirInfoByName(o.Node!, o.Desc!, "x", out _, out _));
    }

    [Fact]
    public void Windows_noise_paths_are_not_found_without_store_calls()
    {
        _fs.InvalidateAll();
        ListDir("\\"); // warm caches
        var before = _store.Calls;
        byte[] sd = null!;
        foreach (var p in new[] { "\\desktop.ini", "\\Thumbs.db", "\\System Volume Information", "\\$RECYCLE.BIN", "\\Autorun.inf", "\\docs\\Desktop.ini", "\\System Volume Information\\tracking.log" })
        {
            Assert.Equal(NtStatus.ObjectNameNotFound, _fs.GetSecurityByName(p, out _, ref sd));
            Assert.Equal(NtStatus.ObjectNameNotFound, Open(p).Status);
        }
        Assert.Equal(before, _store.Calls);
        Assert.DoesNotContain(ListDir("\\"), n => n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Directory_cache_hits_within_ttl_and_invalidation_reloads()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var fs = new VaultWinFspFileSystem(_session, "CryptoMako - test", TimeSpan.FromSeconds(8), () => now);
        byte[] sd = null!;
        fs.GetSecurityByName("\\hello.txt", out _, ref sd);
        var loads = fs.ListingLoads;
        fs.GetSecurityByName("\\empty.bin", out _, ref sd);
        Assert.Equal(loads, fs.ListingLoads); // cache hit

        Put("/later.txt", "x");
        Assert.Equal(NtStatus.ObjectNameNotFound, fs.GetSecurityByName("\\later.txt", out _, ref sd)); // still cached

        fs.InvalidateDirectory("\\");
        Assert.Equal(NtStatus.Success, fs.GetSecurityByName("\\later.txt", out _, ref sd));
        Assert.Equal(loads + 1, fs.ListingLoads);

        Put("/later2.txt", "y");
        now = now.AddSeconds(9); // TTL expired
        Assert.Equal(NtStatus.Success, fs.GetSecurityByName("\\later2.txt", out _, ref sd));
    }

    [Fact]
    public void Read_only_operations_are_rejected()
    {
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.Create("\\new.txt", 0, 0, 0, null!, 0, out _, out _, out _, out _));
        var o = Open("\\hello.txt");
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.Write(o.Node!, o.Desc!, IntPtr.Zero, 0, 1, false, false, out _, out _));
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.Overwrite(o.Node!, o.Desc!, 0, false, 0, out _));
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.SetFileSize(o.Node!, o.Desc!, 0, false, out _));
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.SetBasicInfo(o.Node!, o.Desc!, 0, 0, 0, 0, 0, out _));
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.Rename(o.Node!, o.Desc!, "\\hello.txt", "\\other.txt", false));
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.CanDelete(o.Node!, o.Desc!, "\\hello.txt"));
        Assert.Equal(NtStatus.MediaWriteProtected, _fs.SetVolumeLabel("x", out _));
        Assert.Equal("hello cryptomako\n", Encoding.UTF8.GetString(ReadAll(o.Node!, o.Desc!, 0, 100, out _)));
    }
}
