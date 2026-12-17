using System.Text;

namespace CryptoMako.Vault;

/// <summary>
/// Persistent, thread-safe, rotating file log: %LOCALAPPDATA%\CryptoMako\app.log
/// (app.log.1 .. app.log.3 kept, rotated at 10 MB). Honours the same test isolation as
/// AppPaths: in a test host with CRYPTOMAKO_TEST_ISOLATION=1 it writes only under
/// CRYPTOMAKO_LOCALAPPDATA_DIR and never to the real folder.
/// Warnings, errors and lifecycle lines are always written; Debug lines only when
/// <see cref="DebugEnabled"/> (the "Debug logs" preference) is on.
/// Never throws: logging must not break the app. Callers must not pass secrets.
/// </summary>
public static class AppLog
{
    public const long DefaultMaxBytes = 10L * 1024 * 1024;
    public const int KeepFiles = 3;
    public const string FileName = "app.log";

    private static readonly object Gate = new();
    private static volatile bool _debug;
    private static string? _directoryOverrideForTests;
    private static long _maxBytes = DefaultMaxBytes;

    /// <summary>Extra verbose backup / S3 / Explorer lines ("Debug logs" checkbox).</summary>
    public static bool DebugEnabled
    {
        get => _debug;
        set
        {
            if (_debug == value) return;
            _debug = value;
            Info("debug logs " + (value ? "enabled" : "disabled"));
        }
    }

    /// <summary>Test hook: redirect the log folder and shrink the rotation size.</summary>
    public static void ConfigureForTests(string? directory, long? maxBytes = null)
    {
        lock (Gate)
        {
            _directoryOverrideForTests = directory;
            _maxBytes = maxBytes ?? DefaultMaxBytes;
        }
    }

    public static string? LogDirectory
    {
        get
        {
            try
            {
                if (_directoryOverrideForTests is { } t) return t;
                var real = Path.GetFullPath(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako"));
                var isolation = Environment.GetEnvironmentVariable("CRYPTOMAKO_TEST_ISOLATION") == "1" && IsTestHost();
                var ov = Environment.GetEnvironmentVariable("CRYPTOMAKO_LOCALAPPDATA_DIR");
                if (!isolation) return real;
                if (string.IsNullOrWhiteSpace(ov)) return null; // isolated test without a temp dir: do not write anywhere
                var full = Path.GetFullPath(ov);
                if (string.Equals(full.TrimEnd('\\', '/'), real.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    return null;
                return full;
            }
            catch
            {
                return null;
            }
        }
    }

    public static string? LogPath
    {
        get { var d = LogDirectory; return d is null ? null : Path.Combine(d, FileName); }
    }

    private static bool IsTestHost()
    {
        static bool Match(string? n) => !string.IsNullOrEmpty(n) &&
            (n.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
             || n.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
             || n.StartsWith("ReSharperTestRunner", StringComparison.OrdinalIgnoreCase));
        try { if (Match(Path.GetFileNameWithoutExtension(Environment.ProcessPath))) return true; } catch { }
        try { if (Match(System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name)) return true; } catch { }
        return false;
    }

    public static void Debug(string message)
    {
        if (_debug) Write("DEBUG", message, null);
    }

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    /// <summary>
    /// Mirrors a line from the in-app log. Lines that look like warnings/errors are always
    /// written; other lines are written at INFO as well (lifecycle), so the file always has
    /// the same history the UI log shows.
    /// </summary>
    public static void UiLine(string line)
    {
        var l = line ?? "";
        var lower = l.ToLowerInvariant();
        var level = lower.Contains("error") || lower.Contains("failed") || lower.Contains("exception") || lower.Contains("timed out")
            ? "ERROR"
            : (lower.Contains("warn") || lower.Contains("soft)") || lower.Contains("skipped") ? "WARN" : "INFO");
        Write(level, l, null);
    }

    /// <summary>Exception type and the full inner-exception chain.</summary>
    public static string Describe(Exception ex)
    {
        var sb = new StringBuilder();
        var depth = 0;
        for (Exception? e = ex; e is not null && depth < 8; e = e.InnerException, depth++)
        {
            if (depth > 0) sb.Append(" -> ");
            sb.Append(e.GetType().Name).Append(": ").Append((e.Message ?? "").Replace('\r', ' ').Replace('\n', ' '));
            if (e is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions.Take(4))
                    sb.Append(" [").Append(inner.GetType().Name).Append(": ").Append(inner.Message).Append(']');
            }
        }
        return sb.ToString();
    }

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            var dir = LogDirectory;
            if (dir is null) return;
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [t{Environment.CurrentManagedThreadId}] {message}";
            if (ex is not null) line += " | " + Describe(ex);
            line = line.Replace("\r", "");
            lock (Gate)
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, FileName);
                RotateIfNeeded(path, line.Length + 2);
                File.AppendAllText(path, line + "\n", new UTF8Encoding(false));
            }
        }
        catch
        {
            // never let logging break the app
        }
    }

    private static void RotateIfNeeded(string path, int incoming)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length + incoming <= _maxBytes) return;
            var oldest = path + "." + KeepFiles;
            if (File.Exists(oldest)) File.Delete(oldest);
            for (var i = KeepFiles - 1; i >= 1; i--)
            {
                var src = path + "." + i;
                if (File.Exists(src)) File.Move(src, path + "." + (i + 1));
            }
            File.Move(path, path + ".1");
        }
        catch
        {
            // rotation best effort
        }
    }
}
