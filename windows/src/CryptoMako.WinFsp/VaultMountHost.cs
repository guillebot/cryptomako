using CryptoMako.Vault;
using Fsp;

namespace CryptoMako.WinFsp;

public enum MountResultKind { Mounted, WinFspMissing, Failed }

public sealed record MountResult(MountResultKind Kind, string? MountPoint, int Status, string? Message)
{
    public bool Ok => Kind == MountResultKind.Mounted;
}

/// <summary>
/// Owns one mounted WinFsp drive for one unlocked vault. All <c>Fsp.*</c> usage stays inside this
/// assembly and is reached only when mounting, so constructing other CryptoMako objects never loads WinFsp.
/// Missing WinFsp (DllNotFoundException / TypeInitializationException / EntryPointNotFoundException)
/// is reported as <see cref="MountResultKind.WinFspMissing"/> instead of crashing.
/// </summary>
public sealed class VaultMountHost : IDisposable
{
    private readonly VaultWinFspFileSystem _fs;
    private FileSystemHost? _host;
    private string? _mountPoint;

    public VaultMountHost(VaultSession session, string volumeLabel, TimeSpan? cacheTtl = null)
    {
        _fs = new VaultWinFspFileSystem(session, volumeLabel, cacheTtl);
    }

    public VaultWinFspFileSystem FileSystem => _fs;
    public bool IsMounted => _host is not null;
    public string? MountPoint => _mountPoint;

    /// <summary>Mounts at <paramref name="mountPoint"/> (e.g. "Z:"). Checks WinFsp presence first without loading it.</summary>
    public MountResult Mount(string mountPoint, WinFspRuntime? runtime = null)
    {
        if (string.IsNullOrWhiteSpace(mountPoint)) throw new ArgumentException("mount point required", nameof(mountPoint));
        if (_host is not null) return new MountResult(MountResultKind.Mounted, _mountPoint, 0, null);
        runtime ??= new WinFspRuntime();
        if (!runtime.IsInstalled)
            return new MountResult(MountResultKind.WinFspMissing, null, 0, WinFspRuntime.MissingMessage);
        try
        {
            return MountCore(mountPoint);
        }
        catch (Exception ex) when (IsWinFspLoadFailure(ex))
        {
            return new MountResult(MountResultKind.WinFspMissing, null, 0, WinFspRuntime.MissingMessage + " (" + ex.GetType().Name + ")");
        }
        catch (Exception ex)
        {
            return new MountResult(MountResultKind.Failed, null, 0, ex.Message);
        }
    }

    private MountResult MountCore(string mountPoint)
    {
        var host = new FileSystemHost(_fs);
        var status = host.Mount(mountPoint);
        if (status < 0)
        {
            host.Dispose();
            return new MountResult(MountResultKind.Failed, null, status, $"WinFsp mount at {mountPoint} failed (NTSTATUS 0x{status:X8}).");
        }
        _host = host;
        _mountPoint = host.MountPoint() ?? mountPoint;
        return new MountResult(MountResultKind.Mounted, _mountPoint, status, null);
    }

    public static bool IsWinFspLoadFailure(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException or BadImageFormatException)
                return true;
        return false;
    }

    /// <summary>Unmounts the drive. Safe to call when not mounted.</summary>
    public void Unmount()
    {
        var host = _host;
        _host = null;
        _mountPoint = null;
        if (host is null) return;
        try { host.Unmount(); }
        finally
        {
            host.Dispose();
            _fs.InvalidateAll();
        }
    }

    public void Dispose() => Unmount();
}
