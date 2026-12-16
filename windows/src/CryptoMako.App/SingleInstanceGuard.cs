using System.Security.Cryptography;
using System.Text;

namespace CryptoMako.App;

/// <summary>
/// One running CryptoMako.Desktop per Windows user and config folder. The first launch owns a named
/// mutex; a later launch signals a named auto-reset event (the first instance then brings its main
/// window to the front) and exits before WinUI, CfAPI or backup services start.
/// The names are derived from <see cref="AppPaths.ConfigDir"/>, so isolated test runs (temporary
/// CRYPTOMAKO_APPDATA_DIR) never collide with the installed app or with each other.
/// The mutex is owned by a dedicated thread for the guard's lifetime, so it can be released from any
/// thread and is never abandoned while the process lives.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly ManualResetEventSlim _release = new(false);
    private readonly ManualResetEventSlim _acquired = new(false);
    private Thread? _owner;
    private Thread? _listener;
    private CancellationTokenSource? _listenerCts;
    private Exception? _ownerError;
    private bool _owns;
    private bool _disposed;

    public SingleInstanceGuard(string scopePath)
    {
        ScopeId = ScopeIdFor(scopePath);
        var prefix = OperatingSystem.IsWindows() ? @"Local\" : "";
        MutexName = prefix + "CryptoMako.Desktop.Instance." + ScopeId;
        ActivationEventName = prefix + "CryptoMako.Desktop.Activate." + ScopeId;
        _mutex = new Mutex(false, MutexName);
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName);
    }

    /// <summary>Guard scoped to this process's config folder (<see cref="AppPaths.ConfigDir"/>).</summary>
    public static SingleInstanceGuard ForCurrentConfig() => new(AppPaths.ConfigDir);

    public string ScopeId { get; }
    public string MutexName { get; }
    public string ActivationEventName { get; }

    /// <summary>True when this guard owns the single-instance mutex.</summary>
    public bool IsPrimary => _owns;

    /// <summary>Deterministic short hash of a config folder (case-insensitive, trailing separators ignored).</summary>
    public static string ScopeIdFor(string scopePath)
    {
        var full = Path.GetFullPath(scopePath ?? "");
        var normalized = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows()) normalized = normalized.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash, 0, 12);
    }

    /// <summary>
    /// Tries to become the primary instance. Returns false when another live instance already owns
    /// the mutex. An abandoned mutex (previous instance crashed or was killed) counts as acquired.
    /// </summary>
    public bool TryAcquire(TimeSpan? timeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owns) return true;
        if (_owner is not null) return false;
        var wait = timeout ?? TimeSpan.Zero;
        _owner = new Thread(() =>
        {
            try
            {
                try { _owns = _mutex.WaitOne(wait); }
                catch (AbandonedMutexException) { _owns = true; }
            }
            catch (Exception ex) { _ownerError = ex; }
            finally { _acquired.Set(); }
            if (!_owns) return;
            _release.Wait();
            try { _mutex.ReleaseMutex(); } catch { /* ignore */ }
        })
        {
            IsBackground = true,
            Name = "CryptoMako single-instance mutex",
        };
        _owner.Start();
        _acquired.Wait();
        if (_ownerError is not null) throw new InvalidOperationException("single-instance mutex failed", _ownerError);
        if (!_owns)
        {
            _owner.Join();
            _owner = null;
        }
        return _owns;
    }

    /// <summary>Secondary launch: ask the running instance to show its main window.</summary>
    public bool SignalExistingInstance()
    {
        try { return _activate.Set(); }
        catch { return false; }
    }

    /// <summary>
    /// Primary instance: call <paramref name="onActivate"/> on a background thread whenever another
    /// launch signals. The callback should marshal to the UI thread itself.
    /// </summary>
    public void StartActivationListener(Action onActivate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_owns) throw new InvalidOperationException("only the primary instance listens for activation");
        if (_listener is not null) return;
        var cts = new CancellationTokenSource();
        _listenerCts = cts;
        var token = cts.Token;
        _listener = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activate, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int i;
                try { i = WaitHandle.WaitAny(handles); }
                catch { return; }
                if (i != 0 || token.IsCancellationRequested) return;
                try { onActivate(); }
                catch { /* never kill the listener */ }
            }
        })
        {
            IsBackground = true,
            Name = "CryptoMako single-instance activation",
        };
        _listener.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _listenerCts?.Cancel(); } catch { /* ignore */ }
        try { _listener?.Join(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
        if (_owns)
        {
            _release.Set();
            try { _owner?.Join(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }
            _owns = false;
        }
        try { _listenerCts?.Dispose(); } catch { /* ignore */ }
        try { _activate.Dispose(); } catch { /* ignore */ }
        try { _mutex.Dispose(); } catch { /* ignore */ }
    }
}

