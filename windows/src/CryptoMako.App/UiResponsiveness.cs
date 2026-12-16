using System.Diagnostics;
using System.Text;

namespace CryptoMako.App;

/// <summary>
/// Collects UI update requests from any thread and decides when the UI thread should apply them.
/// At most one apply per <see cref="MinInterval"/> (default 100 ms = 10 updates/s), and an apply
/// only happens when something changed, so a burst of backup progress events costs one UI update.
/// </summary>
public sealed class UiUpdateCoalescer
{
    public static readonly TimeSpan DefaultMinInterval = TimeSpan.FromMilliseconds(100);

    private readonly long _minTicks;
    private readonly Func<long> _clock;
    private int _pending;
    private long _lastApplyTicks;
    private bool _appliedOnce;
    private long _requests;
    private long _applies;

    public UiUpdateCoalescer(TimeSpan? minInterval = null, Func<long>? clock = null)
    {
        var interval = minInterval ?? DefaultMinInterval;
        _minTicks = (long)(interval.TotalSeconds * Stopwatch.Frequency);
        _clock = clock ?? Stopwatch.GetTimestamp;
    }

    /// <summary>Number of MarkDirty calls (diagnostics).</summary>
    public long Requests => Interlocked.Read(ref _requests);

    /// <summary>Number of applies granted by TryBeginApply (diagnostics).</summary>
    public long Applies => Interlocked.Read(ref _applies);

    public bool HasPending => Volatile.Read(ref _pending) != 0;

    /// <summary>Record that the UI is out of date. Cheap; safe from any thread.</summary>
    public void MarkDirty()
    {
        Interlocked.Increment(ref _requests);
        Volatile.Write(ref _pending, 1);
    }

    /// <summary>
    /// Called periodically on the UI thread. Returns true when there is pending work and the
    /// minimum interval since the previous apply has passed; the pending flag is cleared.
    /// </summary>
    public bool TryBeginApply()
    {
        if (Volatile.Read(ref _pending) == 0) return false;
        var now = _clock();
        if (_appliedOnce && now - _lastApplyTicks < _minTicks) return false;
        if (Interlocked.Exchange(ref _pending, 0) == 0) return false;
        _lastApplyTicks = now;
        _appliedOnce = true;
        Interlocked.Increment(ref _applies);
        return true;
    }
}

/// <summary>
/// Remembers which log version the log view shows. The log view is only rewritten when the log
/// changed and the tab that contains it is showing; a hidden tab keeps its old text and is
/// brought up to date from the cached view-model log when the user switches to it.
/// </summary>
public sealed class LogViewCache
{
    private long _shownVersion = -1;
    private bool _visible = true;

    public bool IsVisible => _visible;
    public long ShownVersion => _shownVersion;

    /// <summary>The tab holding the log became visible or hidden. Returns true if the view must be refreshed now.</summary>
    public bool SetVisible(bool visible, long currentVersion)
    {
        _visible = visible;
        return NeedsRender(currentVersion);
    }

    public bool NeedsRender(long currentVersion) => _visible && currentVersion != _shownVersion;

    public void MarkRendered(long version) => _shownVersion = version;

    /// <summary>Forget what is shown (e.g. the control was rebuilt).</summary>
    public void Invalidate() => _shownVersion = -1;
}

/// <summary>
/// Pure logic for the UI-thread stall watchdog: given when a heartbeat was posted to the
/// dispatcher and when it ran, decide whether the UI thread was stalled and format the log line.
/// </summary>
public static class UiStallDetector
{
    public const double DefaultThresholdMs = 50;

    /// <summary>Stall = time the heartbeat waited in the dispatcher queue before running.</summary>
    public static double StallMs(long postedTicks, long ranTicks) =>
        Math.Max(0, (ranTicks - postedTicks) * 1000.0 / Stopwatch.Frequency);

    public static bool IsStall(double stallMs, double thresholdMs = DefaultThresholdMs) => stallMs > thresholdMs;

    public static string FormatLine(DateTime localTime, double stallMs, string? context) =>
        $"{localTime:yyyy-MM-dd HH:mm:ss.fff} ui-stall {stallMs:0} ms context={Clean(context)}";

    public static string FormatSummary(DateTime localTime, TimeSpan window, long heartbeats, long stalls, double maxStallMs, double thresholdMs = DefaultThresholdMs) =>
        $"{localTime:yyyy-MM-dd HH:mm:ss.fff} ui-stall-summary window={window.TotalSeconds:0}s heartbeats={heartbeats} stalls-over-{thresholdMs:0}ms={stalls} max={maxStallMs:0} ms";

    private static string Clean(string? context)
    {
        if (string.IsNullOrWhiteSpace(context)) return "idle";
        var s = context.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > 120 ? s[..120] : s;
    }
}

/// <summary>
/// Append-only text log with a size cap. When the file passes <see cref="MaxBytes"/> it is moved to
/// "&lt;name&gt;.1" (replacing the previous .1), so the log never uses more than about 2x MaxBytes.
/// Write failures are swallowed: diagnostics must never break the app.
/// </summary>
public sealed class CappedLogFile
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly long _maxBytes;

    public CappedLogFile(string path, long maxBytes = 512 * 1024)
    {
        _path = path;
        _maxBytes = Math.Max(1024, maxBytes);
    }

    public string Path => _path;
    public string BackupPath => _path + ".1";

    public void Append(string line)
    {
        lock (_gate)
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var info = new FileInfo(_path);
                if (info.Exists && info.Length >= _maxBytes)
                {
                    try { File.Move(_path, BackupPath, overwrite: true); }
                    catch { File.WriteAllText(_path, ""); }
                }
                File.AppendAllText(_path, line + "\n", new UTF8Encoding(false));
            }
            catch
            {
                // ignore: logging is best effort
            }
        }
    }
}
