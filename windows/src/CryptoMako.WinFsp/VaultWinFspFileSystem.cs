using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CryptoMako.Vault;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace CryptoMako.WinFsp;

/// <summary>NTSTATUS codes used by the read-only vault drive.</summary>
public static class NtStatus
{
    public const int Success = FileSystemBase.STATUS_SUCCESS;
    public const int EndOfFile = FileSystemBase.STATUS_END_OF_FILE;
    public const int ObjectNameNotFound = FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND;
    public const int ObjectPathNotFound = FileSystemBase.STATUS_OBJECT_PATH_NOT_FOUND;
    public const int NotADirectory = FileSystemBase.STATUS_NOT_A_DIRECTORY;
    public const int FileIsADirectory = FileSystemBase.STATUS_FILE_IS_A_DIRECTORY;
    public const int MediaWriteProtected = FileSystemBase.STATUS_MEDIA_WRITE_PROTECTED;
    public const int InvalidDeviceRequest = FileSystemBase.STATUS_INVALID_DEVICE_REQUEST;
    public const int UnexpectedIoError = unchecked((int)0xC00000E9); // STATUS_UNEXPECTED_IO_ERROR
    public const int DataError = unchecked((int)0xC000003E);          // STATUS_DATA_ERROR (authentication failure)
}

/// <summary>
/// Read-only WinFsp file system over an unlocked <see cref="VaultSession"/> (WinFsp Phase 2).
/// Reads go through <see cref="VaultSession.OpenReaderAsync"/> (Phase 1 range reads), so plaintext is
/// never written to disk and files over 2 GiB / 4 GiB work. Writes are refused with
/// STATUS_MEDIA_WRITE_PROTECTED until Phase 3.
/// </summary>
public sealed class VaultWinFspFileSystem : FileSystemBase
{
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(8);

    private static readonly HashSet<string> NoiseNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "Thumbs.db", "System Volume Information", "$RECYCLE.BIN", "Autorun.inf",
    };

    private readonly VaultSession _session;
    private readonly string _volumeLabel;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _clock;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CacheEntry> _dirCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CacheEntry(DateTime LoadedUtc, IReadOnlyList<VaultNode> Nodes);

    /// <summary>Number of directory listings fetched from the vault (tests observe cache hits).</summary>
    internal int ListingLoads { get; private set; }

    public VaultWinFspFileSystem(VaultSession session, string volumeLabel, TimeSpan? cacheTtl = null, Func<DateTime>? clock = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _volumeLabel = string.IsNullOrWhiteSpace(volumeLabel) ? "CryptoMako" : volumeLabel.Trim();
        _ttl = cacheTtl ?? DefaultCacheTtl;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public string VolumeLabel => _volumeLabel;

    // ---- paths -------------------------------------------------------------------------------

    /// <summary>Converts a WinFsp path (<c>\a\b</c>) to a vault path (<c>/a/b</c>).</summary>
    public static string ToVaultPath(string? winPath)
    {
        if (string.IsNullOrEmpty(winPath)) return "/";
        var p = winPath.Replace('\\', '/');
        while (p.Contains("//", StringComparison.Ordinal)) p = p.Replace("//", "/", StringComparison.Ordinal);
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1) p = p.TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }

    /// <summary>Converts a vault path (<c>/a/b</c>) to a WinFsp path (<c>\a\b</c>).</summary>
    public static string ToWindowsPath(string vaultPath)
    {
        var p = ToVaultPath(vaultPath).Replace('/', '\\');
        return p;
    }

    /// <summary>True when any component is a Windows bookkeeping name we hide (never hits the store).</summary>
    public static bool IsNoisePath(string vaultPath)
    {
        foreach (var part in vaultPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (NoiseNames.Contains(part)) return true;
        return false;
    }

    private static string ParentOf(string vaultPath)
    {
        var i = vaultPath.LastIndexOf('/');
        return i <= 0 ? "/" : vaultPath[..i];
    }

    private static string NameOf(string vaultPath)
    {
        var i = vaultPath.LastIndexOf('/');
        return vaultPath[(i + 1)..];
    }

    // ---- listing cache -----------------------------------------------------------------------

    private IReadOnlyList<VaultNode> ListDirectory(string dirVaultPath)
    {
        var now = _clock();
        lock (_cacheLock)
        {
            if (_dirCache.TryGetValue(dirVaultPath, out var hit) && now - hit.LoadedUtc < _ttl)
                return hit.Nodes;
        }
        var nodes = _session.ListNodesAsync(dirVaultPath).ConfigureAwait(false).GetAwaiter().GetResult();
        var visible = nodes.Where(n => !NoiseNames.Contains(n.CleartextName)).ToList();
        lock (_cacheLock)
        {
            ListingLoads++;
            _dirCache[dirVaultPath] = new CacheEntry(now, visible);
        }
        return visible;
    }

    /// <summary>Drops the cached listing of one directory (Phase 3 calls this after writes).</summary>
    public void InvalidateDirectory(string path)
    {
        var key = ToVaultPath(path);
        lock (_cacheLock) _dirCache.Remove(key);
    }

    /// <summary>Drops every cached listing.</summary>
    public void InvalidateAll()
    {
        lock (_cacheLock) _dirCache.Clear();
    }

    private enum LookupKind { Found, NotFound, ParentNotFound, ParentNotDirectory }

    private sealed record Lookup(LookupKind Kind, VaultNode? Node, bool IsRoot = false);

    /// <summary>Resolves a vault path through the parent's cached listing (case-insensitive, preserving stored case).</summary>
    private Lookup Resolve(string vaultPath)
    {
        if (vaultPath == "/") return new Lookup(LookupKind.Found, null, IsRoot: true);
        if (IsNoisePath(vaultPath)) return new Lookup(LookupKind.NotFound, null);

        var parent = ParentOf(vaultPath);
        var parentLookup = Resolve(parent);
        if (parentLookup.Kind != LookupKind.Found)
            return new Lookup(LookupKind.ParentNotFound, null);
        if (!parentLookup.IsRoot && parentLookup.Node!.Kind != NodeKind.Directory)
            return new Lookup(LookupKind.ParentNotDirectory, null);

        IReadOnlyList<VaultNode> children;
        try { children = ListDirectory(parent); }
        catch (DirectoryNotFoundException) { return new Lookup(LookupKind.ParentNotFound, null); }
        catch (FileNotFoundException) { return new Lookup(LookupKind.ParentNotFound, null); }

        var name = NameOf(vaultPath);
        var node = children.FirstOrDefault(n => string.Equals(n.CleartextName, name, StringComparison.Ordinal))
                   ?? children.FirstOrDefault(n => string.Equals(n.CleartextName, name, StringComparison.OrdinalIgnoreCase));
        return node is null ? new Lookup(LookupKind.NotFound, null) : new Lookup(LookupKind.Found, node);
    }

    private static int StatusFor(Lookup l) => l.Kind switch
    {
        LookupKind.NotFound => NtStatus.ObjectNameNotFound,
        LookupKind.ParentNotFound => NtStatus.ObjectPathNotFound,
        LookupKind.ParentNotDirectory => NtStatus.ObjectPathNotFound,
        _ => NtStatus.Success,
    };

    private static bool IsDir(Lookup l) => l.IsRoot || l.Node?.Kind == NodeKind.Directory;

    private static long CleartextSize(VaultNode? n)
        => n is null || n.Kind == NodeKind.Directory ? 0 : Cryptor.EstimateCleartextSize(n.Size ?? 0);

    private static FileInfo MakeInfo(Lookup l)
    {
        var dir = IsDir(l);
        var size = (ulong)CleartextSize(l.Node);
        var now = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        return new FileInfo
        {
            FileAttributes = (dir ? (uint)FileAttributes.Directory : (uint)FileAttributes.Normal) | (uint)FileAttributes.ReadOnly,
            FileSize = size,
            AllocationSize = (size + 4095) / 4096 * 4096,
            CreationTime = now,
            LastAccessTime = now,
            LastWriteTime = now,
            ChangeTime = now,
            IndexNumber = 0,
        };
    }

    private static string NormalizedFor(Lookup l, string vaultPath)
    {
        if (l.IsRoot) return "\\";
        var parent = ParentOf(vaultPath);
        return ToWindowsPath(parent == "/" ? "/" + l.Node!.CleartextName : parent + "/" + l.Node!.CleartextName);
    }

    private static int MapException(Exception ex) => ex switch
    {
        FileNotFoundException => NtStatus.ObjectNameNotFound,
        DirectoryNotFoundException => NtStatus.ObjectPathNotFound,
        AuthenticationTagMismatchException => NtStatus.DataError,
        CryptographicException => NtStatus.DataError,
        _ => NtStatus.UnexpectedIoError,
    };

    // ---- WinFsp operations ---------------------------------------------------------------------

    public override int Init(object Host)
    {
        var host = (FileSystemHost)Host;
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        host.VolumeSerialNumber = (uint)Random.Shared.Next();
        host.FileSystemName = "CryptoMako";
        return NtStatus.Success;
    }

    public override int GetVolumeInfo(out VolumeInfo VolumeInfo)
    {
        VolumeInfo = default;
        const ulong total = 1UL << 40; // virtual 1 TiB volume
        VolumeInfo.TotalSize = total;
        VolumeInfo.FreeSize = 0; // read-only
        VolumeInfo.SetVolumeLabel(_volumeLabel.Length > 32 ? _volumeLabel[..32] : _volumeLabel);
        return NtStatus.Success;
    }

    public override int GetSecurityByName(string FileName, out uint FileAttributes, ref byte[] SecurityDescriptor)
    {
        FileAttributes = 0;
        try
        {
            var path = ToVaultPath(FileName);
            var l = Resolve(path);
            if (l.Kind != LookupKind.Found) return StatusFor(l);
            FileAttributes = MakeInfo(l).FileAttributes;
            // SecurityDescriptor stays as provided by the host (default security); no ACLs stored in the vault.
            return NtStatus.Success;
        }
        catch (Exception ex) { return MapException(ex); }
    }

    public override int Open(string FileName, uint CreateOptions, uint GrantedAccess, out object FileNode, out object FileDesc,
        out FileInfo FileInfo, out string NormalizedName)
    {
        FileNode = null!;
        FileDesc = null!;
        FileInfo = default;
        NormalizedName = null!;
        try
        {
            var path = ToVaultPath(FileName);
            var l = Resolve(path);
            if (l.Kind != LookupKind.Found) return StatusFor(l);
            var isDir = IsDir(l);
            if ((CreateOptions & FILE_DIRECTORY_FILE) != 0 && !isDir) return NtStatus.NotADirectory;
            if ((CreateOptions & FILE_NON_DIRECTORY_FILE) != 0 && isDir) return NtStatus.FileIsADirectory;

            var canonical = l.IsRoot ? "/" : (ParentOf(path) == "/" ? "/" + l.Node!.CleartextName : ParentOf(path) + "/" + l.Node!.CleartextName);
            var handle = new VaultFileHandle(_session, canonical, isDir, CleartextSize(l.Node), l);
            FileNode = handle;
            FileDesc = handle;
            FileInfo = MakeInfo(l);
            NormalizedName = ToWindowsPath(canonical);
            return NtStatus.Success;
        }
        catch (Exception ex) { return MapException(ex); }
    }

    public override void Close(object FileNode, object FileDesc)
    {
        (FileDesc as VaultFileHandle ?? FileNode as VaultFileHandle)?.Dispose();
    }

    public override int Read(object FileNode, object FileDesc, IntPtr Buffer, ulong Offset, uint Length, out uint BytesTransferred)
    {
        BytesTransferred = 0;
        var h = FileDesc as VaultFileHandle ?? FileNode as VaultFileHandle;
        if (h is null) return NtStatus.InvalidDeviceRequest;
        if (h.IsDirectory) return NtStatus.FileIsADirectory;
        if (Offset > long.MaxValue || (long)Offset >= h.Size || Length == 0)
            return Length == 0 ? NtStatus.Success : NtStatus.EndOfFile;
        try
        {
            var want = (int)Math.Min(Length, (ulong)(h.Size - (long)Offset));
            var buf = new byte[want];
            var got = h.Read((long)Offset, buf);
            if (got == 0) return NtStatus.EndOfFile;
            Marshal.Copy(buf, 0, Buffer, got);
            BytesTransferred = (uint)got;
            return NtStatus.Success;
        }
        catch (Exception ex) { return MapException(ex); }
    }

    public override int GetFileInfo(object FileNode, object FileDesc, out FileInfo FileInfo)
    {
        FileInfo = default;
        var h = FileDesc as VaultFileHandle ?? FileNode as VaultFileHandle;
        if (h is null) return NtStatus.InvalidDeviceRequest;
        FileInfo = MakeInfo((Lookup)h.Lookup);
        return NtStatus.Success;
    }

    private sealed class DirCursor
    {
        public List<(string Name, FileInfo Info)>? Entries;
        public int Index;
    }

    private List<(string Name, FileInfo Info)> DirectoryEntries(VaultFileHandle dir)
    {
        var list = new List<(string, FileInfo)>();
        var dot = MakeInfo(new Lookup(LookupKind.Found, null, IsRoot: true));
        list.Add((".", dot));
        list.Add(("..", dot));
        foreach (var n in ListDirectory(dir.VaultPath).OrderBy(n => n.CleartextName, StringComparer.OrdinalIgnoreCase))
        {
            var l = new Lookup(LookupKind.Found, n);
            list.Add((n.CleartextName, MakeInfo(l)));
        }
        return list;
    }

    public override bool ReadDirectoryEntry(object FileNode, object FileDesc, string Pattern, string Marker, ref object Context,
        out string FileName, out FileInfo FileInfo)
    {
        FileName = null!;
        FileInfo = default;
        var h = FileDesc as VaultFileHandle ?? FileNode as VaultFileHandle;
        if (h is null || !h.IsDirectory) return false;
        if (Context is not DirCursor cursor)
        {
            cursor = new DirCursor { Entries = DirectoryEntries(h) };
            if (!string.IsNullOrEmpty(Marker))
            {
                var idx = cursor.Entries.FindIndex(e => string.Equals(e.Name, Marker, StringComparison.OrdinalIgnoreCase));
                cursor.Index = idx >= 0 ? idx + 1 : cursor.Entries.FindIndex(e => string.Compare(e.Name, Marker, StringComparison.OrdinalIgnoreCase) > 0);
                if (cursor.Index < 0) cursor.Index = cursor.Entries.Count;
            }
            Context = cursor;
        }
        if (cursor.Index >= cursor.Entries!.Count) return false;
        var e = cursor.Entries[cursor.Index++];
        FileName = e.Name;
        FileInfo = e.Info;
        return true;
    }

    public override int GetDirInfoByName(object FileNode, object FileDesc, string FileName, out string NormalizedName, out FileInfo FileInfo)
    {
        NormalizedName = null!;
        FileInfo = default;
        var h = FileDesc as VaultFileHandle ?? FileNode as VaultFileHandle;
        if (h is null) return NtStatus.InvalidDeviceRequest;
        if (!h.IsDirectory) return NtStatus.NotADirectory;
        if (FileName is "." or "..")
        {
            NormalizedName = FileName;
            FileInfo = MakeInfo(new Lookup(LookupKind.Found, null, IsRoot: true));
            return NtStatus.Success;
        }
        try
        {
            var child = h.VaultPath == "/" ? "/" + FileName : h.VaultPath + "/" + FileName;
            var l = Resolve(child);
            if (l.Kind != LookupKind.Found) return l.Kind == LookupKind.NotFound ? NtStatus.ObjectNameNotFound : StatusFor(l);
            NormalizedName = l.Node!.CleartextName;
            FileInfo = MakeInfo(l);
            return NtStatus.Success;
        }
        catch (Exception ex) { return MapException(ex); }
    }

    // ---- read-only: refuse every modification ---------------------------------------------------

    public override int Create(string FileName, uint CreateOptions, uint GrantedAccess, uint FileAttributes, byte[] SecurityDescriptor,
        ulong AllocationSize, out object FileNode, out object FileDesc, out FileInfo FileInfo, out string NormalizedName)
    {
        FileNode = null!;
        FileDesc = null!;
        FileInfo = default;
        NormalizedName = null!;
        return NtStatus.MediaWriteProtected;
    }

    public override int Write(object FileNode, object FileDesc, IntPtr Buffer, ulong Offset, uint Length, bool WriteToEndOfFile,
        bool ConstrainedIo, out uint BytesTransferred, out FileInfo FileInfo)
    {
        BytesTransferred = 0;
        FileInfo = default;
        return NtStatus.MediaWriteProtected;
    }

    public override int Overwrite(object FileNode, object FileDesc, uint FileAttributes, bool ReplaceFileAttributes, ulong AllocationSize, out FileInfo FileInfo)
    {
        FileInfo = default;
        return NtStatus.MediaWriteProtected;
    }

    public override int SetFileSize(object FileNode, object FileDesc, ulong NewSize, bool SetAllocationSize, out FileInfo FileInfo)
    {
        FileInfo = default;
        return NtStatus.MediaWriteProtected;
    }

    public override int SetBasicInfo(object FileNode, object FileDesc, uint FileAttributes, ulong CreationTime, ulong LastAccessTime,
        ulong LastWriteTime, ulong ChangeTime, out FileInfo FileInfo)
    {
        FileInfo = default;
        return NtStatus.MediaWriteProtected;
    }

    public override int Rename(object FileNode, object FileDesc, string FileName, string NewFileName, bool ReplaceIfExists)
        => NtStatus.MediaWriteProtected;

    public override int CanDelete(object FileNode, object FileDesc, string FileName)
        => NtStatus.MediaWriteProtected;

    public override int SetVolumeLabel(string VolumeLabel, out VolumeInfo VolumeInfo)
    {
        VolumeInfo = default;
        return NtStatus.MediaWriteProtected;
    }
}

/// <summary>Per-open state. The Phase 1 reader is opened lazily on first read and disposed on Close.</summary>
public sealed class VaultFileHandle : IDisposable
{
    private readonly VaultSession _session;
    private readonly object _lock = new();
    private IVaultFileReader? _reader;
    private bool _disposed;

    internal VaultFileHandle(VaultSession session, string vaultPath, bool isDirectory, long size, object lookup)
    {
        _session = session;
        VaultPath = vaultPath;
        IsDirectory = isDirectory;
        Size = size;
        Lookup = lookup;
    }

    public string VaultPath { get; }
    public bool IsDirectory { get; }
    public long Size { get; }
    internal object Lookup { get; }
    internal bool ReaderOpened => _reader is not null;

    internal int Read(long offset, byte[] buffer)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _reader ??= _session.OpenReaderAsync(VaultPath).ConfigureAwait(false).GetAwaiter().GetResult();
            var total = 0;
            while (total < buffer.Length)
            {
                var n = _reader.ReadAsync(offset + total, buffer.AsMemory(total)).AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
                if (n <= 0) break;
                total += n;
            }
            return total;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _reader?.Dispose();
            _reader = null;
        }
    }
}
