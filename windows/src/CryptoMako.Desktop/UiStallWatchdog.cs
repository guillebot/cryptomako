using System.Diagnostics;
using CryptoMako.App;
using Microsoft.UI.Dispatching;

namespace CryptoMako.Desktop;

/// <summary>
/// UI-thread stall watchdog. A background thread posts a heartbeat to the window's DispatcherQueue
/// every <see cref="HeartbeatInterval"/>; the time the heartbeat waits before the UI thread runs it is
/// the UI-thread stall. Stalls over 50 ms are written (duration + context tag) to
/// %LOCALAPPDATA%\CryptoMako\ui-stalls.log (size capped), and a summary line is written every minute.
/// The heartbeat itself does no UI work.
/// </summary>
internal sealed class UiStallWatchdog : IDisposable
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan SummaryInterval = TimeSpan.FromMinutes(1);
    public const double ThresholdMs = UiStallDetector.DefaultThresholdMs;

    private readonly DispatcherQueue _dispatcher;
    private readonly CappedLogFile _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private volatile string _context = "startup";
    private int _outstanding;
    private long _postedTicks;
    private long _heartbeats;
    private long _stalls;
    private double _maxStallMs;
    private long _lastStallLogTicks;
    private int _gc0AtPost, _gc1AtPost, _gc2AtPost;
    // Last UI work done through Track, so a stall logged with a generic context can still name it.
    private volatile string _lastWork = "";
    private long _lastWorkEndTicks;
    private double _lastWorkMs;

    public UiStallWatchdog(DispatcherQueue dispatcher, string logPath)
    {
        _dispatcher = dispatcher;
        _log = new CappedLogFile(logPath);
        _thread = new Thread(Run) { IsBackground = true, Name = "CryptoMako UI stall watchdog" };
    }

    public string LogPath => _log.Path;

    /// <summary>Short tag describing what the UI thread is doing, written with each stall.</summary>
    public string Context
    {
        get => _context;
        set => _context = value;
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread with the context tag set to <paramref name="tag"/>.</summary>
    public void Track(string tag, Action action)
    {
        var prev = _context;
        _context = tag;
        var start = Stopwatch.GetTimestamp();
        try { action(); }
        finally
        {
            _context = prev;
            _lastWorkMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            _lastWorkEndTicks = Stopwatch.GetTimestamp();
            _lastWork = tag;
        }
    }

    public void Start()
    {
        _log.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ui-stall-watchdog started threshold={ThresholdMs:0}ms heartbeat={HeartbeatInterval.TotalMilliseconds:0}ms version={typeof(UiStallWatchdog).Assembly.GetName().Version} informational={InformationalVersion()}");
        _thread.Start();
    }

    private static string InformationalVersion() =>
        typeof(UiStallWatchdog).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "";

    private void Run()
    {
        var windowStart = Stopwatch.GetTimestamp();
        while (!_cts.IsCancellationRequested)
        {
            if (Interlocked.CompareExchange(ref _outstanding, 1, 0) == 0)
            {
                _postedTicks = Stopwatch.GetTimestamp();
                _gc0AtPost = GC.CollectionCount(0);
                _gc1AtPost = GC.CollectionCount(1);
                _gc2AtPost = GC.CollectionCount(2);
                if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, OnHeartbeat))
                    Interlocked.Exchange(ref _outstanding, 0);
            }
            var now = Stopwatch.GetTimestamp();
            if ((now - windowStart) * 1.0 / Stopwatch.Frequency >= SummaryInterval.TotalSeconds)
            {
                WriteSummary(now - windowStart);
                windowStart = now;
            }
            try { Task.Delay(HeartbeatInterval, _cts.Token).Wait(_cts.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void OnHeartbeat()
    {
        var ran = Stopwatch.GetTimestamp();
        var stall = UiStallDetector.StallMs(_postedTicks, ran);
        Interlocked.Exchange(ref _outstanding, 0);
        _heartbeats++;
        if (stall > _maxStallMs) _maxStallMs = stall;
        if (!UiStallDetector.IsStall(stall, ThresholdMs)) return;
        _stalls++;
        // A long freeze delays one heartbeat; log at most 20 stall lines per second.
        if (_lastStallLogTicks != 0 && (ran - _lastStallLogTicks) * 1000.0 / Stopwatch.Frequency < 50) return;
        _lastStallLogTicks = ran;
        // Attribute the stall: GC collections that ran while the heartbeat waited, and the most
        // recent tracked UI work if it ended within the last 250 ms.
        var gc = $"+{GC.CollectionCount(0) - _gc0AtPost}/+{GC.CollectionCount(1) - _gc1AtPost}/+{GC.CollectionCount(2) - _gc2AtPost}";
        var last = _lastWork;
        var sinceLast = _lastWorkEndTicks == 0 ? double.MaxValue : (ran - _lastWorkEndTicks) * 1000.0 / Stopwatch.Frequency;
        var lastText = last.Length > 0 && sinceLast <= 250 ? $"{last}:{_lastWorkMs:0}ms" : "-";
        _log.Append(UiStallDetector.FormatLine(DateTime.Now, stall, _context) + $" gc={gc} last={lastText}");
    }

    private void WriteSummary(long windowTicks)
    {
        var window = TimeSpan.FromSeconds(windowTicks * 1.0 / Stopwatch.Frequency);
        // If a heartbeat is still queued, the current wait counts toward the max.
        var pendingMs = Volatile.Read(ref _outstanding) == 1 ? UiStallDetector.StallMs(_postedTicks, Stopwatch.GetTimestamp()) : 0;
        _log.Append(UiStallDetector.FormatSummary(DateTime.Now, window, _heartbeats, _stalls, Math.Max(_maxStallMs, pendingMs), ThresholdMs)
            + " context=" + _context);
        _heartbeats = 0;
        _stalls = 0;
        _maxStallMs = 0;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* ignore */ }
    }
}
